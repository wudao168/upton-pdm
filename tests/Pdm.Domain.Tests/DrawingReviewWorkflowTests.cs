using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class DrawingReviewWorkflowTests
{
    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Fact]
    public async Task LegacySharedDrawingReviewsAllModelLinksAndWritesPropertiesOnce()
    {
        var (repository, workflow, _, drawing) = await PrepareSharedDrawingAsync();
        var review = await CreateLegacySharedDrawingReviewAsync(repository, drawing);
        Assert.Equal(3, review.Items.Count);
        var item = review.Items[0];
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "共享工程图通过"), "drawing-reviewer", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, review.State);
        Assert.All(review.Items, value => Assert.Equal(DrawingReviewTargetState.Approved, value.DrawingState));
        Assert.Single(review.Items.Select(value => value.DrawingReviewedAt).Distinct());
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);
        var writeback = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        Assert.All(review.Items, value => Assert.Equal(writeback.Id, value.DrawingWritebackId));
        await workflow.StartCadPropertyWritebackAsync(writeback.Id, "cad-client", UserRole.Administrator, default);
        var result = await CheckInAsync(repository, drawing.Id, "cad-client", writeback.Properties, 'E', drawingReviewWritebackId: writeback.Id);
        await workflow.CompleteCadPropertyWritebackAsync(writeback.Id, result.Version!.Id, "cad-client", UserRole.Administrator, default);
        review = (await repository.FindDrawingReviewPackageAsync(review.Id, default))!;
        Assert.Equal(DrawingReviewPackageState.Approved, review.State);
        Assert.All(review.Items, value => Assert.Equal(result.Version.Id, value.DrawingResultVersionId));
    }

    [Fact]
    public async Task SharedDrawingReturnResubmitAndRevokeKeepAllModelLinksInSync()
    {
        var (repository, workflow, _, drawing) = await PrepareSharedDrawingAsync();
        var review = await CreateLegacySharedDrawingReviewAsync(repository, drawing);
        var item = review.Items[0];
        async Task<DrawingReviewPackage> Decide(DrawingReviewDecision decision, string actor = "drawing-reviewer") =>
            await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
                new(DrawingReviewTarget.Drawing2D, decision, "测试意见"), actor, UserRole.Administrator, default);
        review = await Decide(DrawingReviewDecision.Approve);
        review = await Decide(DrawingReviewDecision.Revoke);
        Assert.Equal(DrawingReviewPackageState.InReview, review.State);
        Assert.All(review.Items, value => Assert.Equal(DrawingReviewTargetState.Pending, value.DrawingState));
        review = await Decide(DrawingReviewDecision.Approve);
        review = await Decide(DrawingReviewDecision.RequestChanges, "manager");
        Assert.All(review.Items, value => Assert.Equal(DrawingReviewTargetState.ChangesRequested, value.DrawingState));
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(item.DrawingDocumentId!.Value, default));
        review = await workflow.ResubmitDrawingReviewItemAsync(review.Id, item.Id, "submitter", UserRole.Administrator, default);
        Assert.All(review.Items, value => Assert.Equal(DrawingReviewTargetState.Pending, value.DrawingState));
        review = await Decide(DrawingReviewDecision.Approve);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, review.State);
    }

    [Fact]
    public async Task SharedDrawingCannotBypassBlockingMarkupOnAnotherModelLink()
    {
        var (repository, workflow, _, drawing) = await PrepareSharedDrawingAsync();
        var review = await CreateLegacySharedDrawingReviewAsync(repository, drawing);
        await workflow.AddDrawingReviewMarkupAsync(review.Id,
            new(review.Items[1].Id, DrawingReviewTarget.Drawing2D, null, null, null, "尺寸需确认", DrawingReviewMarkupSeverity.Blocking),
            "drawing-reviewer", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideDrawingReviewTargetAsync(review.Id, review.Items[0].Id,
            new(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, null), "drawing-reviewer", UserRole.Administrator, default));
    }

    private static async Task<(InMemoryPdmRepository Repository, PdmWorkflowService Workflow, PdmDocument Model, PdmDocument Drawing)> PrepareSharedDrawingAsync()
    {
        var fixture = await PrepareReviewAsync();
        var rows = (await fixture.Repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ToList();
        for (var index = 1; index <= 2; index++)
        {
            var model = await fixture.Repository.RegisterDocumentAsync(
                new(ProjectId, $"SHARED-{index}", "共享图纸模型", $"SHARED-{index}.SLDPRT", DocumentKind.Part), "designer", default);
            await CheckInAsync(fixture.Repository, model.Id, "designer", new Dictionary<string, string?>(), (char)('C' + index));
            var drawing = await fixture.Repository.RegisterDocumentAsync(
                new(ProjectId, fixture.Drawing.DrawingNumber, fixture.Drawing.Name, fixture.Drawing.FileName, DocumentKind.Drawing, RelatedModelDocumentId: model.Id), "designer", default);
            Assert.Equal(fixture.Drawing.Id, drawing.Id);
            rows.Add(rows[0] with { Id = Guid.NewGuid(), SourceDocumentId = model.Id, Sequence = index + 1 });
        }
        await fixture.Repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, rows, default);
        return fixture;
    }

    private static async Task<DrawingReviewPackage> CreateLegacySharedDrawingReviewAsync(InMemoryPdmRepository repository, PdmDocument drawing)
    {
        var id = Guid.NewGuid();
        var version = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var items = new List<DrawingReviewItem>();
        foreach (var row in await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default))
        {
            var model = (await repository.ListDocumentVersionsAsync(row.SourceDocumentId!.Value, default)).First();
            items.Add(CreateReviewItem(id, model.DocumentId, drawing.Id) with {
                ModelVersionId = model.Id, ModelState = DrawingReviewTargetState.NotRequired,
                DrawingVersionId = version.Id, DrawingRevision = version.Revision.Display, DrawingSha256 = version.Sha256,
                DrawingCreatedBy = version.CreatedBy, BomItemId = row.Id });
        }
        return await repository.CreateDrawingReviewPackageAsync(new DrawingReviewPackage {
            Id=id,ProjectId=ProjectId,Number="DR-LEGACY-SHARED",State=DrawingReviewPackageState.InReview,
            CreatedBy="submitter",CreatedAt=DateTimeOffset.UtcNow,Supervisor="manager",SupervisorName="机械主管",Items=items },default);
    }

    [Fact]
    public async Task CandidateDetectsNewDrawingArchiveAgainstReleasedVersion()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        async Task<DrawingReviewCandidate> Candidate() => Assert.Single(
            await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default));
        Assert.False((await Candidate()).HasUnreleasedDrawingChanges);
        var source = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var original = await CreateLegacyReleasePackageAsync(repository);
        var id = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, "admin", "admin", ApprovalDecision.Approved, "通过", DateTimeOffset.UtcNow);
        var package = await repository.CreateReleasePackageAsync(original with { Id = id, State = ReleasePackageState.Publishing, ApprovalTasks = [task] }, default);
        await repository.PublishDocumentVersionAsync(drawing.Id, source.Id, package.Id, task.Id, "admin", default);
        Assert.False((await Candidate()).HasUnreleasedDrawingChanges);
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'F');
        var candidate = await Candidate();
        Assert.True(candidate.HasUnreleasedDrawingChanges);
        Assert.Equal(DrawingReviewCandidateState.Ready, candidate.State);
    }
    [Fact]
    public async Task ReleasedReviewRetiresOldWritebackWithoutChangingVersions()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);
        var source = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var release = await CreateLegacyReleasePackageAsync(repository);
        var id = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, "admin", "admin", ApprovalDecision.Approved, "通过", DateTimeOffset.UtcNow);
        var published = await repository.CreateReleasePackageAsync(release with { Id = id, State = ReleasePackageState.Publishing, ApprovalTasks = [task] }, default);
        await repository.PublishDocumentVersionAsync(drawing.Id, source.Id, published.Id, task.Id, "admin", default);
        Assert.Equal(0, await workflow.CompleteReleasedDrawingReviewWritebacksAsync(default));
        await repository.MarkPublishedAsync(published.Id, "test-release", DateTimeOffset.UtcNow, default);
        var versions = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).Select(version => version.Id).ToArray();
        Assert.Equal(1, await workflow.CompleteReleasedDrawingReviewWritebacksAsync(default));
        Assert.Equal(0, await workflow.CompleteReleasedDrawingReviewWritebacksAsync(default));
        Assert.Equal(versions, (await repository.ListDocumentVersionsAsync(drawing.Id, default)).Select(version => version.Id));
        Assert.Single(await repository.ListDocumentVersionsAsync(model.Id, default));
        Assert.Equal(DrawingReviewPackageState.Approved, (await repository.FindDrawingReviewPackageAsync(review.Id, default))!.State);
        var oldTask = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        Assert.Equal(CadPropertyWritebackStatus.Superseded, oldTask.Status);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.StartCadPropertyWritebackAsync(oldTask.Id, "cad-client", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.CheckoutAsync(drawing.Id, "cad-client",
            Guid.NewGuid(), "TEST-WS", DateTimeOffset.UtcNow.AddMinutes(15), oldTask.Id, default));
    }

    [Fact]
    public async Task SubmitterCanListEligibleAssignedReviewersWithoutRoleAdministrationPermission()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.UpdateUserAsync("submitter", "主设", UserRole.Engineer, "Engineer", ["Engineer"], true, default);
        await repository.UpdateUserAsync("reviewer", "指定审核员", UserRole.ProcessReviewer, "ProcessReviewer", ["ProcessReviewer"], true, default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "viewer", "只读人员", "unused", UserRole.ProductionViewer, true), default);

        var reviewers = await workflow.ListDrawingReviewersAsync(ProjectId, "submitter", UserRole.Engineer, default);

        Assert.Contains(reviewers, reviewer => reviewer.Username == "reviewer");
        Assert.DoesNotContain(reviewers, reviewer => reviewer.Username == "submitter");
        Assert.DoesNotContain(reviewers, reviewer => reviewer.Username == "viewer");
    }

    [Fact]
    public async Task ProjectDesignLeadRequiresConfiguredProjectScopeBeforeAssignmentAndReview()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.UpdateUserAsync("submitter", "发起人", UserRole.Engineer, "Engineer", ["Engineer"], true, default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "design-lead", "项目主设", "unused", UserRole.Engineer, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "other-engineer", "其他工程师", "unused", UserRole.Engineer, true), default);
        await repository.SetMainProjectStaffingAsync(ProjectId,
            new SetMainProjectStaffingCommand("manager", [], ["design-lead"]), "admin", default);

        Assert.False(await repository.HasUserPermissionAsync("design-lead", UserRole.Engineer, PermissionCodes.DrawingReviewDecide, default));
        var reviewers = await workflow.ListDrawingReviewersAsync(ProjectId, "submitter", UserRole.Engineer, default);
        Assert.DoesNotContain(reviewers, reviewer => reviewer.Username == "design-lead");
        await PermissionTestUsers.Scope(repository, "Engineer", PermissionCodes.DrawingReviewDecide, "project-lead");
        var lead = (await repository.FindUserAsync("design-lead", default))!;
        Assert.False(AuthorizationPolicy.GlobalAllows(await repository.GetAuthorizationSettingsAsync(default), lead, lead.CompanyId, PermissionCodes.DrawingReviewDecide));
        reviewers = await workflow.ListDrawingReviewersAsync(ProjectId, "submitter", UserRole.Engineer, default);
        Assert.Contains(reviewers, reviewer => reviewer.Username == "design-lead");
        Assert.DoesNotContain(reviewers, reviewer => reviewer.Username == "other-engineer");

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["design-lead"], "submitter", UserRole.Engineer, default);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, package.Items[0].Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "通过"),
            "design-lead", UserRole.Engineer, default);

        Assert.Equal("design-lead", Assert.Single(package.Items).DrawingReviewer);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);
    }

    [Fact]
    public async Task AssignedReviewerCompletesItemsBeforeMechanicalSupervisorFinalApproval()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var modelVersion = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        var drawingVersion = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var bomItem = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var packageId = Guid.NewGuid();
        var package = await repository.CreateDrawingReviewPackageAsync(new DrawingReviewPackage
        {
            Id = packageId,
            ProjectId = ProjectId,
            Number = $"DR-TWO-STAGE-{packageId:N}",
            State = DrawingReviewPackageState.InReview,
            CreatedBy = "submitter",
            CreatedAt = DateTimeOffset.UtcNow,
            AssignedReviewers = ["reviewer"],
            AssignedReviewerNames = ["指定审核员"],
            Supervisor = "manager",
            SupervisorName = "机械主管",
            Items = [new DrawingReviewItem
            {
                Id = Guid.NewGuid(), PackageId = packageId, BomItemId = bomItem.Id,
                DrawingNumber = drawing.DrawingNumber, Name = drawing.Name,
                ModelDocumentId = model.Id, ModelVersionId = modelVersion.Id, ModelRevision = modelVersion.Revision.Display,
                ModelSha256 = modelVersion.Sha256, ModelCreatedBy = modelVersion.CreatedBy, ModelState = DrawingReviewTargetState.NotRequired,
                DrawingDocumentId = drawing.Id, DrawingVersionId = drawingVersion.Id, DrawingRevision = drawingVersion.Revision.Display,
                DrawingSha256 = drawingVersion.Sha256, DrawingCreatedBy = drawingVersion.CreatedBy, DrawingState = DrawingReviewTargetState.Pending
            }]
        }, default);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, package.Items[0].Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, null),
            "other-reviewer", UserRole.Administrator, default));
        package = await workflow.DecideDrawingReviewTargetAsync(
            package.Id, package.Items[0].Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "审核通过"),
            "reviewer", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);

        package = await workflow.DecideDrawingReviewSupervisorAsync(package.Id,
            new DecideDrawingReviewSupervisorCommand(DrawingReviewDecision.Approve, "批准"), "manager", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.WritingProperties, package.State);
        Assert.Equal("manager", package.SupervisorReviewedBy);
        Assert.NotNull(package.SupervisorReviewedAt);
    }

    [Fact]
    public async Task ParallelAssignedReviewersLetAnyOneApproveAndRejectOutsiders()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-b", "审图员乙", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a", "reviewer-b"], "submitter", UserRole.Administrator, default);

        Assert.Equal(["reviewer-a", "reviewer-b"], package.AssignedReviewers);
        Assert.Equal("manager", package.Supervisor);
        var item = Assert.Single(package.Items);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "越权审核"),
            "outsider", UserRole.ProcessReviewer, default));

        package = await workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "审图员乙通过"),
            "reviewer-b", UserRole.ProcessReviewer, default);

        var reviewed = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.Approved, reviewed.DrawingState);
        Assert.Equal("reviewer-b", reviewed.DrawingReviewer);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);
    }

    [Fact]
    public async Task ApprovedItemCanBeRevokedBackToPendingReview()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "通过"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        Assert.Equal(DrawingReviewTargetState.Approved, Assert.Single(package.Items).DrawingState);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Revoke, null),
            "outsider", UserRole.ProcessReviewer, default));

        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Revoke, "撤销重审"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        var revoked = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.Pending, revoked.DrawingState);
        Assert.Null(revoked.DrawingReviewer);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        Assert.Null(package.SupervisorReviewedAt);
    }

    [Fact]
    public async Task CreatorCanWithdrawAChangesRequestedPackageSoItCanBeRestarted()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "审图通过"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);

        // 机械主管整单退回（升级前的旧路径，历史数据里仍可能存在）。
        package = await workflow.DecideDrawingReviewSupervisorAsync(package.Id,
            new DecideDrawingReviewSupervisorCommand(DrawingReviewDecision.RequestChanges, "整单退回"), "manager", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.ChangesRequested, package.State);

        package = await workflow.ResubmitDrawingReviewItemAsync(package.Id, item.Id, "submitter", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        Assert.Equal(DrawingReviewTargetState.Pending, Assert.Single(package.Items).DrawingState);
        Assert.Null(package.SupervisorReviewedAt);

        // 发起人仍可撤销本单。
        package = await workflow.WithdrawDrawingReviewPackageAsync(package.Id, "改不动，撤回重新发起", "submitter", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.Withdrawn, package.State);
        Assert.Equal("submitter", package.WithdrawnBy);
    }

    [Fact]
    public async Task RequestingChangesOnOneDrawingKeepsTheReviewOpenAndCanBeUndone()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.RequestChanges, "尺寸标注需修改"),
            "reviewer-a", UserRole.ProcessReviewer, default);

        // 单张退回只影响该图纸，审核单保持审图人审核，其余图纸可以继续审核。
        Assert.Equal(DrawingReviewTargetState.ChangesRequested, Assert.Single(package.Items).DrawingState);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        // 退回后立即释放该图档的编辑锁，设计者可以直接改图。
        Assert.DoesNotContain(drawing.Id, await repository.ListActiveDrawingReviewDocumentIdsAsync(ProjectId, default));
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));

        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Revoke, "撤销退回"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        var reset = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.Pending, reset.DrawingState);
        Assert.Null(reset.DrawingComment);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        // 撤销退回回到待审核后重新锁定。
        Assert.Contains(drawing.Id, await repository.ListActiveDrawingReviewDocumentIdsAsync(ProjectId, default));
        Assert.True(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));
    }

    [Fact]
    public async Task ResubmittingARejectedDrawingCanReuseItsCurrentVersionAndReopensTheReview()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.RequestChanges, "尺寸标注需修改"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        item = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.ChangesRequested, item.DrawingState);

        // 非发起人（包括该图档设计者）不能代替重新提交。
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "other-engineer", "其他工程师", "unused", UserRole.Engineer, true), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ResubmitDrawingReviewItemAsync(
            package.Id, item.Id, "other-engineer", UserRole.Engineer, default));
        var designerBlocked = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.ResubmitDrawingReviewItemAsync(
            package.Id, item.Id, "designer", UserRole.Administrator, default));
        Assert.Contains("审核发起人", designerBlocked.Message);

        // 审批退回本身不应限制重新提交；是否形成新存档版本由设计者自行决定。
        package = await workflow.ResubmitDrawingReviewItemAsync(package.Id, item.Id, "submitter", UserRole.Administrator, default);
        var resubmitted = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.Pending, resubmitted.DrawingState);
        Assert.Equal(item.DrawingVersionId, resubmitted.DrawingVersionId);
        Assert.Equal(item.DrawingRevision, resubmitted.DrawingRevision);
        Assert.Equal(item.DrawingSha256, resubmitted.DrawingSha256);
        Assert.Null(resubmitted.DrawingReviewer);
        Assert.Null(resubmitted.DrawingComment);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        // 重新提交后该图档重新回到审核锁定状态。
        Assert.Contains(drawing.Id, await repository.ListActiveDrawingReviewDocumentIdsAsync(ProjectId, default));
        Assert.True(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));
    }

    [Fact]
    public async Task MechanicalSupervisorReturnsOnlyTheSelectedDrawingInsteadOfTheWholePackage()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(
            ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "审图通过"),
            "reviewer-a", UserRole.ProcessReviewer, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);

        // 机械主管节点不能按图"通过"（批准是整单操作），也不能由非主管退回。
        var wrongDecision = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, null),
            "manager", UserRole.Administrator, default));
        Assert.Contains("整单批准", wrongDecision.Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.RequestChanges, "尺寸链需复核"),
            "reviewer-a", UserRole.ProcessReviewer, default));

        // 主管退回：只退回这一张，审核单回到审图节点，等设计者改完重新提交后再审。
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.RequestChanges, "尺寸链需复核"),
            "manager", UserRole.Administrator, default);
        var returned = Assert.Single(package.Items);
        Assert.Equal(DrawingReviewTargetState.ChangesRequested, returned.DrawingState);
        Assert.Equal("尺寸链需复核", returned.DrawingComment);
        Assert.Equal("manager", returned.DrawingReviewer);
        Assert.Equal(DrawingReviewPackageState.InReview, package.State);
        Assert.Null(package.SupervisorReviewedAt);
    }

    [Fact]
    public async Task UnassignedReviewerNodeAcceptsAnyDrawingReviewerThenRequiresMechanicalSupervisor()
    {
        var (_, workflow, _, _) = await PrepareReviewAsync();
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        Assert.Empty(package.AssignedReviewers);
        Assert.Equal("manager", package.Supervisor);

        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "审图员通过"),
            "reviewer", UserRole.ProcessReviewer, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, package.State);

        package = await ApproveAsMechanicalSupervisorAsync(workflow, package);

        Assert.Equal(DrawingReviewPackageState.WritingProperties, package.State);
        Assert.Equal("manager", package.SupervisorReviewedBy);
    }

    [Fact]
    public async Task AssignedReviewerReceivesDrawingReviewNotification()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-a", "审图员甲", "unused", UserRole.ProcessReviewer, true), default);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "reviewer-b", "审图员乙", "unused", UserRole.ProcessReviewer, true), default);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, null, ["reviewer-a"], "submitter", UserRole.Administrator, default);

        var notification = Assert.Single(await repository.ListUserNotificationsAsync("reviewer-a", 50, default));
        Assert.Equal("DrawingReviewAssigned", notification.Category);
        Assert.Equal("待审图纸", notification.Title);
        Assert.Contains(package.Number, notification.Content);
        Assert.Empty(await repository.ListUserNotificationsAsync("reviewer-b", 50, default));
    }

    [Fact]
    public async Task ReenteredSupervisorNodeGetsANewUnreadNotificationAndApprovalNotifiesSubmitter()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await PermissionTestUsers.Ensure(repository, ("reviewer", UserRole.ProcessReviewer));
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        async Task ApproveReview() => package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "通过"), "reviewer", UserRole.ProcessReviewer, default);
        await ApproveReview();
        var first = Assert.Single(await repository.ListUserNotificationsAsync("manager", 50, default), notice => notice.Category == "DrawingReviewSupervisorApproval");
        await repository.ResolveUserNotificationAsync(first.Id, "manager", DateTimeOffset.UtcNow, default);
        for (var round = 0; round < 2; round++)
        {
            await workflow.DecideDrawingReviewSupervisorAsync(package.Id,
                new(DrawingReviewDecision.RequestChanges, "请复核"), "manager", UserRole.Administrator, default);
            await workflow.ResubmitDrawingReviewItemAsync(package.Id, item.Id, "submitter", UserRole.Administrator, default);
            await ApproveReview();
        }
        var approvals = (await repository.ListUserNotificationsAsync("manager", 50, default)).Where(notice => notice.Category == "DrawingReviewSupervisorApproval").ToArray();
        Assert.Equal(3, approvals.Length);
        Assert.Equal(3, approvals.Select(notice => notice.SourceKey).Distinct().Count());
        Assert.Null(approvals.OrderByDescending(notice => notice.CreatedAt).First().ReadAt);
        Assert.Equal(2, (await repository.ListUserNotificationsAsync("reviewer", 50, default)).Count(notice => notice.Category == "DrawingReviewResubmitted"));
        Assert.Equal(2, (await repository.ListUserNotificationsAsync("submitter", 50, default)).Count(notice => notice.Category == "DrawingReviewChangesRequested"));
        var inbox = new NotificationInboxService(repository, new InMemoryProjectPlanningRepository(), repository, new InMemoryValidationPlanRepository(), TimeProvider.System);
        await inbox.ReconcileAsync("manager", default);
        Assert.Single(await repository.ListUnreadUserNotificationsAsync("manager", default));
        await ApproveAsMechanicalSupervisorAsync(workflow, package);
        var result = Assert.Single(await repository.ListUserNotificationsAsync("submitter", 50, default), notice => notice.Category == "DrawingReviewApproved");
        Assert.Contains(package.Number, result.Content);
        Assert.Contains("机械主管", result.Content);
        Assert.Null(result.ReadAt);
        Assert.NotNull(result.ResolvedAt);
        await inbox.ReconcileAsync(null, default);
        Assert.All(await repository.ListUserNotificationsAsync("manager", 50, default), notice => Assert.NotNull(notice.ResolvedAt));
        Assert.Null(Assert.Single(await repository.ListUserNotificationsAsync("submitter", 50, default), notice => notice.Category == "DrawingReviewApproved").ReadAt);
    }

    [Fact]
    public async Task DrawingReviewNotifiesOpenReviewersSupervisorAndSubmitter()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        await repository.UpdateUserAsync("reviewer", "审图员", UserRole.ProcessReviewer, "ProcessReviewer", ["ProcessReviewer"], true, default);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        Assert.Single(await repository.ListUserNotificationsAsync("reviewer", 50, default));
        Assert.Empty(await repository.ListUserNotificationsAsync("submitter", 50, default));

        var item = Assert.Single(package.Items);
        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "通过"),
            "reviewer", UserRole.ProcessReviewer, default);
        Assert.Contains(await repository.ListUserNotificationsAsync("manager", 50, default),
            notification => notification.Category == "DrawingReviewSupervisorApproval");

        await workflow.DecideDrawingReviewSupervisorAsync(package.Id,
            new DecideDrawingReviewSupervisorCommand(DrawingReviewDecision.RequestChanges, "尺寸链需复核"), "manager", UserRole.Administrator, default);
        Assert.Contains(await repository.ListUserNotificationsAsync("submitter", 50, default),
            notification => notification.Category == "DrawingReviewChangesRequested");
    }

    [Fact]
    public async Task LegacyInFlightReviewWithoutSupervisorCompletesInSingleStage()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var modelVersion = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        var drawingVersion = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var bomItem = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var packageId = Guid.NewGuid();
        var package = await repository.CreateDrawingReviewPackageAsync(new DrawingReviewPackage
        {
            Id = packageId,
            ProjectId = ProjectId,
            Number = $"DR-LEGACY-{packageId:N}",
            State = DrawingReviewPackageState.InReview,
            CreatedBy = "submitter",
            CreatedAt = DateTimeOffset.UtcNow,
            Items = [new DrawingReviewItem
            {
                Id = Guid.NewGuid(), PackageId = packageId, BomItemId = bomItem.Id,
                DrawingNumber = drawing.DrawingNumber, Name = drawing.Name,
                ModelDocumentId = model.Id, ModelVersionId = modelVersion.Id, ModelRevision = modelVersion.Revision.Display,
                ModelSha256 = modelVersion.Sha256, ModelCreatedBy = modelVersion.CreatedBy, ModelState = DrawingReviewTargetState.NotRequired,
                DrawingDocumentId = drawing.Id, DrawingVersionId = drawingVersion.Id, DrawingRevision = drawingVersion.Revision.Display,
                DrawingSha256 = drawingVersion.Sha256, DrawingCreatedBy = drawingVersion.CreatedBy, DrawingState = DrawingReviewTargetState.Pending
            }]
        }, default);

        package = await workflow.DecideDrawingReviewTargetAsync(package.Id, package.Items[0].Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "升级前审核单通过"),
            "reviewer", UserRole.ProcessReviewer, default);

        Assert.Equal(DrawingReviewPackageState.WritingProperties, package.State);
    }

    [Fact]
    public async Task DrawingReviewSubmissionRequiresConfiguredMechanicalSupervisor()
    {
        var (_, workflow, _, _) = await PrepareReviewAsync();

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.CreateDrawingReviewPackageAsync(ProjectId, "no-department", UserRole.Administrator, default));

        Assert.Contains("尚未配置机械主管", blocked.Message);
    }

    [Fact]
    public async Task DesignerCannotReviewOwnDrawingAndBlockingMarkupMustBeResolved()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        Assert.StartsWith("DR-PRJ-2026-018-0-", package.Number);
        var item = Assert.Single(package.Items);

        var selfReview = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, null),
            "designer", UserRole.Administrator, default));
        Assert.Contains("不能审核自己", selfReview.Message);

        package = await workflow.AddDrawingReviewMarkupAsync(package.Id,
            new AddDrawingReviewMarkupCommand(item.Id, DrawingReviewTarget.Drawing2D, "A页", null, null, "孔位尺寸需要确认", DrawingReviewMarkupSeverity.Blocking),
            "reviewer", UserRole.Administrator, default);
        var markup = Assert.Single(package.Markups);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "表达清晰"),
            "reviewer", UserRole.Administrator, default));

        await workflow.ResolveDrawingReviewMarkupAsync(package.Id, markup.Id, "reviewer", UserRole.Administrator, default);
        package = await workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "表达清晰"),
            "reviewer", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewTargetState.Approved, Assert.Single(package.Items).DrawingState);
    }

    [Fact]
    public async Task ModelTargetCannotBeReviewedInThe2DOnlyWorkflow()
    {
        var (_, workflow, _, _) = await PrepareReviewAsync();
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.DecideDrawingReviewTargetAsync(
            package.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Model3D, DrawingReviewDecision.Approve, null),
            "reviewer", UserRole.Administrator, default));

        Assert.Contains("仅审核2D工程图", blocked.Message);
        Assert.Equal(DrawingReviewTargetState.NotRequired, item.ModelState);
    }

    [Fact]
    public async Task ExplicitSelfReviewGrantAllowsDesignerToReviewOwnDrawing()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        await PermissionTestUsers.Grant(repository, "Administrator", AuthorizationActions.SelfReview);
        try
        {
            package = await workflow.DecideDrawingReviewTargetAsync(
                package.Id,
                item.Id,
                new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "开发者自审验证"),
                "designer",
                UserRole.Administrator,
                default);
        }
        finally
        {
            TenantContext.Clear();
        }

        Assert.Equal(DrawingReviewTargetState.Approved, Assert.Single(package.Items).DrawingState);
    }

    [Fact]
    public async Task ActiveDrawingReviewLocksOnlyTheDrawing()
    {
        var (_, workflow, model, drawing) = await PrepareReviewAsync();
        await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);

        var editableModel = await workflow.CheckoutAsync(
            model.Id, "designer", UserRole.Administrator, Guid.NewGuid(), "TEST-WS", default);
        var drawingBlocked = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.CheckoutAsync(
            drawing.Id, "designer", UserRole.Administrator, Guid.NewGuid(), "TEST-WS", default));

        Assert.Equal(model.Id, editableModel.Id);
        Assert.Contains("图纸审核", drawingBlocked.Message);
    }

    [Fact]
    public async Task WithdrawnDrawingReviewKeepsHistoryAndReleasesDocumentLocks()
    {
        var (_, workflow, model, drawing) = await PrepareReviewAsync();
        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);

        var withdrawn = await workflow.WithdrawDrawingReviewPackageAsync(package.Id, "审核范围选择有误", "submitter", UserRole.Administrator, default);

        Assert.Equal(DrawingReviewPackageState.Withdrawn, withdrawn.State);
        Assert.Equal("submitter", withdrawn.WithdrawnBy);
        Assert.Equal("审核范围选择有误", withdrawn.WithdrawalReason);
        Assert.NotNull(withdrawn.WithdrawnAt);
        await workflow.CheckoutAsync(model.Id, "designer", UserRole.Administrator, Guid.NewGuid(), "TEST-WS", default);
        await workflow.CheckoutAsync(drawing.Id, "designer", UserRole.Administrator, Guid.NewGuid(), "TEST-WS", default);
    }

    [Fact]
    public async Task DrawingReviewCanBeCreatedForSelectedCandidateOnly()
    {
        var (repository, workflow, model, _) = await PrepareReviewAsync();
        var standardModel = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "STD-SELECT", "待选择标准件", "STD-SELECT.SLDPRT", DocumentKind.Part),
            "designer",
            default);
        var standardDrawing = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "STD-SELECT", "待选择标准件工程图", "STD-SELECT.SLDDRW", DocumentKind.Drawing, RelatedModelDocumentId: standardModel.Id),
            "designer",
            default);
        await CheckInAsync(repository, standardModel.Id, "designer", new Dictionary<string, string?>(), 'C');
        await CheckInAsync(repository, standardDrawing.Id, "designer", new Dictionary<string, string?>(), 'D');
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.Standard, 1, "STD-SELECT", "待选择标准件", 1, "件", null, "STD-SELECT", "W1", true)
            {
                SourceDocumentId = standardModel.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);

        var candidates = await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default);
        Assert.Contains(candidates, candidate => candidate.ModelDocumentId == model.Id && candidate.State == DrawingReviewCandidateState.Ready);
        Assert.DoesNotContain(candidates, candidate => candidate.ModelDocumentId == standardModel.Id);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, [model.Id], "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        Assert.Equal(model.Id, item.ModelDocumentId);
        Assert.Equal(DrawingReviewTargetState.NotRequired, item.ModelState);
    }

    [Fact]
    public async Task AbandoningPendingWritebacksCompletesReviewAndReleasesEditLock()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);
        Assert.Equal(DrawingReviewPackageState.WritingProperties, review.State);
        var writeback = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        Assert.Equal(CadPropertyWritebackStatus.Pending, writeback.Status);
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));

        // 只有审核发起人、项目经理或系统管理员可以放弃写入。
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.AbandonDrawingReviewWritebacksAsync(review.Id, "客户端一直没回写", "other-engineer", UserRole.Engineer, default));

        var completed = await workflow.AbandonDrawingReviewWritebacksAsync(review.Id, "客户端一直没回写", "submitter", UserRole.Administrator, default);

        Assert.Equal(DrawingReviewPackageState.Approved, completed.State);
        Assert.NotNull(completed.ApprovedAt);
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));
        Assert.Empty(await repository.ListActiveDrawingReviewDocumentIdsAsync(ProjectId, default));
        Assert.Equal(CadPropertyWritebackStatus.Superseded, Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default)).Status);
        var notification = Assert.Single(await repository.ListUserNotificationsAsync("submitter", 50, default), candidate => candidate.Category == "DrawingReviewWritebackAbandoned");
        Assert.Contains("未写入审核标记", notification.Title);
    }

    [Fact]
    public async Task TimedOutReviewWritebacksAreCompletedAutomatically()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);

        Assert.Empty(await repository.ListTimedOutDrawingReviewWritebackPackageIdsAsync(DateTimeOffset.UtcNow.AddHours(-24), default));
        Assert.Equal([review.Id], await repository.ListTimedOutDrawingReviewWritebackPackageIdsAsync(DateTimeOffset.UtcNow.AddHours(24), default));

        // 负的超时阈值等价于“所有待回写都已超时”，用于验证后台兜底会自动完成审核并释放编辑锁。
        var completed = await workflow.CompleteTimedOutDrawingReviewWritebacksAsync(TimeSpan.FromHours(-24), default);

        Assert.Equal(1, completed);
        Assert.Equal(DrawingReviewPackageState.Approved, (await repository.FindDrawingReviewPackageAsync(review.Id, default))!.State);
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));
    }

    [Fact]
    public async Task ApprovedDrawingCanBeEditedWhileOldWritebackCannotOverwriteIt()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        Assert.Equal(DrawingReviewPackageState.PendingSupervisorApproval, review.State);
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);
        Assert.Equal(DrawingReviewPackageState.WritingProperties, review.State);

        var lockedIds = await repository.ListActiveDrawingReviewDocumentIdsAsync(ProjectId, default);
        Assert.DoesNotContain(model.Id, lockedIds);
        Assert.DoesNotContain(drawing.Id, lockedIds);

        var writeback = (await repository.ListCadPropertyWritebacksAsync(ProjectId, default))
            .Single(request => request.SourceDocumentId == drawing.Id);
        var sessionId = Guid.NewGuid();
        var checkedOut = await workflow.CheckoutAsync(drawing.Id, "cad-client", UserRole.Administrator,
            sessionId, "TEST-WS", default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.StartCadPropertyWritebackAsync(
            writeback.Id, "cad-client", UserRole.Administrator, default));
        var modelVersionsBefore = (await repository.ListDocumentVersionsAsync(model.Id, default)).Select(version => version.Id).ToArray();
        var root = new DocumentReferenceNode(Guid.NewGuid(), checkedOut.Id, checkedOut.DrawingNumber, checkedOut.FileName,
            checkedOut.Name, checkedOut.Kind, "默认", 1, ReferenceNodeStatus.Normal, checkedOut.Revision, "cad-client", []);
        var commit = new DocumentVersionCommit(
            new StoredFile($"versions/{checkedOut.FileName}", 128, new string('E', 64), DateTimeOffset.UtcNow),
            "批准后修改工程图",
            writeback.Properties,
            new CadReferenceSnapshot(Guid.NewGuid(), ProjectId, checkedOut.Id, DateTimeOffset.UtcNow, "cad-client", root, new string('F', 64)),
            [],
            []);

        var changed = await repository.CheckInVersionAsync(drawing.Id, "cad-client", sessionId, commit, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.StartCadPropertyWritebackAsync(
            writeback.Id, "cad-client", UserRole.Administrator, default));
        Assert.Equal(changed.Version!.Id, (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First().Id);
        Assert.Equal(modelVersionsBefore, (await repository.ListDocumentVersionsAsync(model.Id, default)).Select(version => version.Id));
        Assert.Equal(DrawingReviewTargetState.Approved, (await repository.FindDrawingReviewPackageAsync(review.Id, default))!.Items.Single().DrawingState);
        Assert.False(await repository.IsDocumentUnderActiveDrawingReviewAsync(drawing.Id, default));
        Assert.Equal(0, await workflow.CompleteReleasedDrawingReviewWritebacksAsync(default));
    }

    [Fact]
    public async Task DrawingReviewCandidateUsesLinkedDrawingNumberInsteadOfBomMaterialCode()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "02041000000", "机架组件", 1, "件", "Q235B", null, "W1", true)
            {
                SourceDocumentId = model.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);

        var candidate = Assert.Single(await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default));

        Assert.Equal(drawing.DrawingNumber, candidate.DrawingNumber);
        Assert.NotEqual("02041000000", candidate.DrawingNumber);
    }

    [Fact]
    public async Task FormalNonStandardReleaseAcceptsSupervisorApprovalBeforePropertyWriteback()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(
            review.Id, item.Id, new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await ApproveAsMechanicalSupervisorAsync(workflow, review);
        Assert.Equal(DrawingReviewPackageState.WritingProperties, review.State);

        // 主管批准即代表2D审核结论成立；属性写回由CAD客户端异步执行，不再阻塞发布提交。
        var release = await CreateLegacyReleasePackageAsync(repository);
        var submitted = await workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(ReleasePackageState.ProcessReview, submitted.State);

        var writebacks = await repository.ListCadPropertyWritebacksAsync(ProjectId, default);
        var request = Assert.Single(writebacks);
        Assert.Equal(drawing.Id, request.SourceDocumentId);
        Assert.Equal("2D", request.Properties["PLM_审图对象"]);
        Assert.Equal("drawing-reviewer", request.Properties["校对"]);
        await workflow.StartCadPropertyWritebackAsync(request.Id, "cad-client", UserRole.Administrator, default);
        var result = await CheckInAsync(repository, request.SourceDocumentId, "cad-client", request.Properties, 'D', drawingReviewWritebackId: request.Id);
        var writebackVersion = Assert.IsType<DocumentVersion>(result.Version);
        Assert.Equal(DocumentVersionChangeKind.PropertyWriteback, writebackVersion.ChangeKind);
        Assert.Empty(await repository.ListCadPropertyWritebackVersionsAsync(ProjectId, default));
        await workflow.CompleteCadPropertyWritebackAsync(request.Id, writebackVersion.Id, "cad-client", UserRole.Administrator, default);

        var writebackRevision = Assert.Single(await repository.ListCadPropertyWritebackVersionsAsync(ProjectId, default));
        Assert.Equal(request.SourceDocumentId, writebackRevision.DocumentId);
        Assert.Equal(writebackVersion.Id, writebackRevision.VersionId);
        Assert.Equal(writebackVersion.Revision.Display, writebackRevision.Revision);

        review = await repository.FindDrawingReviewPackageAsync(review.Id, default) ?? throw new InvalidOperationException();
        Assert.Equal(DrawingReviewPackageState.Approved, review.State);
        Assert.All(review.Items, current =>
        {
            Assert.Equal(DrawingReviewTargetState.NotRequired, current.ModelState);
            Assert.Equal(DrawingReviewTargetState.Marked, current.DrawingState);
            Assert.Null(current.ModelResultVersionId);
            Assert.NotNull(current.DrawingResultVersionId);
        });
    }

    [Fact]
    public async Task NonStandardLongLeadDraftRequiresFrozenDrawingsForSubmission()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var release = await CreateNonStandardLongLeadReleasePackageAsync(repository, ReleasePackageState.Draft);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("缺少可审核的冻结图纸", blocked.Message);
        Assert.Contains(release.NonStandardBomSnapshot.Single().Specification ?? release.NonStandardBomSnapshot.Single().DrawingNumber!, blocked.Message);
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(release.Id, default))!.State);
    }

    [Fact]
    public async Task NonStandardLongLeadApprovalRechecksCompletedDrawingReview()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var release = await CreateNonStandardLongLeadReleasePackageAsync(repository, ReleasePackageState.ProcessReview);
        var task = Assert.Single(release.ApprovalTasks);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.DecideAsync(task.Id, "admin", UserRole.Administrator, ApprovalDecision.Approved, "同意", default));

        Assert.Contains("尚无已完成", blocked.Message);
        Assert.Null((await repository.FindReleasePackageAsync(release.Id, default))!.ApprovalTasks.Single().Decision);
    }

    [Fact]
    public async Task NewDrawingVersionAfterReviewBlocksFormalRelease()
    {
        var (repository, workflow, _, drawing) = await PrepareReviewAsync();
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await repository.FindDrawingReviewPackageAsync(review.Id, default) ?? throw new InvalidOperationException();
        await ApproveAsMechanicalSupervisorAsync(workflow, review);
        var writeback = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        await workflow.StartCadPropertyWritebackAsync(writeback.Id, "cad-client", UserRole.Administrator, default);
        var marked = await CheckInAsync(repository, drawing.Id, "cad-client", writeback.Properties, 'D', drawingReviewWritebackId: writeback.Id);
        await workflow.CompleteCadPropertyWritebackAsync(writeback.Id, Assert.IsType<DocumentVersion>(marked.Version).Id, "cad-client", UserRole.Administrator, default);
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'E');
        var release = await CreateLegacyReleasePackageAsync(repository);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("2D版本已变化", blocked.Message);
    }

    [Fact]
    public async Task FormalReleaseRejectsNonStandardRowWithoutSourceDocuments()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var items = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ToList();
        items.Add(new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, "02040000005", "夹紧胶2", 1, "件", "PU(90°)", null, "W1", true)
        {
            Source = "Manual",
            IsManuallyRetained = true
        });
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, items, default);
        var release = await CreateLegacyReleasePackageAsync(repository);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("没有来源模型", blocked.Message);
        Assert.Contains("02040000005", blocked.Message);
    }

    [Fact]
    public async Task FormalReleaseRejectsUnreviewedSecondDrawing()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var alternateDrawing = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "A01-100-ALT", "机架备用工程图", "A01-100-ALT.SLDDRW", DocumentKind.Drawing,
                RelatedModelDocumentId: model.Id),
            "designer",
            default);
        await CheckInAsync(repository, alternateDrawing.Id, "designer", new Dictionary<string, string?>(), 'C');
        var modelVersion = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        var drawingVersion = (await repository.ListDocumentVersionsAsync(drawing.Id, default)).First();
        var packageId = Guid.NewGuid();
        await repository.CreateDrawingReviewPackageAsync(new DrawingReviewPackage
        {
            Id = packageId,
            ProjectId = ProjectId,
            Number = "DR-MULTIPLE-DRAWINGS",
            State = DrawingReviewPackageState.Approved,
            CreatedBy = "reviewer",
            CreatedAt = DateTimeOffset.UtcNow,
            ApprovedAt = DateTimeOffset.UtcNow,
            Items =
            [
                new DrawingReviewItem
                {
                    Id = Guid.NewGuid(), PackageId = packageId, BomItemId = Guid.NewGuid(), DrawingNumber = "A01-100", Name = "机架组件",
                    ModelDocumentId = model.Id, ModelVersionId = modelVersion.Id, ModelRevision = modelVersion.Revision.Display,
                    ModelSha256 = modelVersion.Sha256, ModelCreatedBy = modelVersion.CreatedBy, ModelState = DrawingReviewTargetState.Marked,
                    DrawingDocumentId = drawing.Id, DrawingVersionId = drawingVersion.Id, DrawingRevision = drawingVersion.Revision.Display,
                    DrawingSha256 = drawingVersion.Sha256, DrawingCreatedBy = drawingVersion.CreatedBy, DrawingState = DrawingReviewTargetState.Marked
                }
            ]
        }, default);
        var release = await CreateLegacyReleasePackageAsync(repository);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("尚未审核通过", blocked.Message);
    }

    [Fact]
    public async Task ManualNonStandardQuantityStillRequiresCompletedDrawingReview()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var items = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default))
            .Select(item => item with { Quantity = 2 })
            .ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, items, default);
        var release = await CreateLegacyReleasePackageAsync(repository);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(release.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("尚无已完成的2D图纸审核", blocked.Message);
    }

    [Fact]
    public async Task ActiveReviewOnlyExcludesItsOwnDocumentsFromTheNextPackage()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var unrelatedModel = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "OTHER-001", "其他审核模型", "OTHER-001.SLDPRT", DocumentKind.Part),
            "other-designer",
            default);
        var unrelatedDrawing = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "OTHER-001", "其他审核工程图", "OTHER-001.SLDDRW", DocumentKind.Drawing,
                RelatedModelDocumentId: unrelatedModel.Id),
            "other-designer",
            default);
        await CheckInAsync(repository, unrelatedModel.Id, "other-designer", new Dictionary<string, string?>(), 'E');
        await CheckInAsync(repository, unrelatedDrawing.Id, "other-designer", new Dictionary<string, string?>(), 'F');
        var unrelatedPackageId = Guid.NewGuid();
        await repository.CreateDrawingReviewPackageAsync(new DrawingReviewPackage
        {
            Id = unrelatedPackageId,
            ProjectId = ProjectId,
            Number = "DR-UNRELATED",
            State = DrawingReviewPackageState.InReview,
            CreatedBy = "another-submitter",
            CreatedAt = DateTimeOffset.UtcNow,
            Items = [CreateReviewItem(unrelatedPackageId, unrelatedModel.Id, unrelatedDrawing.Id)]
        }, default);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(package.Items);
        Assert.Equal(model.Id, item.ModelDocumentId);
        Assert.Equal(drawing.Id, item.DrawingDocumentId);

        var duplicate = await Assert.ThrowsAsync<PdmConflictException>(() =>
            workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default));
        Assert.Contains("均已在审核中", duplicate.Message);
    }

    [Fact]
    public async Task ManualBomRowsWithoutSourceDocumentsAreVisibleAsBlockersWithoutHidingLinkedDrawings()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var bomItems = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ToList();
        bomItems.Add(new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, "02040000005", "夹紧胶2", 1, "件", "PU(90°)", null, "W1", true)
        {
            Source = "Manual"
        });
        bomItems.Add(new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 3, "02040000010", "抓手定位圆柱销", 1, "件", "SUS304", null, "W1", true)
        {
            Source = "Manual"
        });
        var historical = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 4,
            "02040000011", "历史记录", 3, "件", "SUS304", null, "A1", true)
        {
            Source = "U9History",
            SourceQuantityState = new(null, 3, null)
            {
                History = new(Guid.NewGuid(), "001", "7", "02010007092", "A1", 1,
                    "02040000011", "件", 3, "[]", "", DateTimeOffset.UtcNow)
            }
        };
        bomItems.Add(historical);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, bomItems, default);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);

        var item = Assert.Single(package.Items);
        Assert.Equal(model.Id, item.ModelDocumentId);
        Assert.Equal(drawing.Id, item.DrawingDocumentId);
        var blockers = (await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default))
            .Where(candidate => candidate.ModelDocumentId is null)
            .ToArray();
        Assert.Equal(2, blockers.Length);
        Assert.All(blockers, blocker =>
        {
            Assert.Equal(DrawingReviewCandidateState.Unavailable, blocker.State);
            Assert.Equal(blocker.CandidateId, blocker.BomItemId);
            Assert.Contains("没有来源模型", blocker.Reason);
        });
    }

    [Fact]
    public async Task NonStandardAssemblyWithoutDrawingIsUnavailableForReview()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var assembly = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "A01-200", "非标装配体", "A01-200.SLDASM", DocumentKind.Assembly),
            "designer",
            default);
        await CheckInAsync(repository, assembly.Id, "designer", new Dictionary<string, string?>(), 'E', true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "A01-200", "非标装配体", 1, "件", "Q235B", null, "W1", true)
            {
                SourceDocumentId = assembly.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);

        var candidate = Assert.Single(await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default));
        Assert.Equal(assembly.Id, candidate.ModelDocumentId);
        Assert.Equal(DrawingReviewCandidateState.Unavailable, candidate.State);
        Assert.Contains("缺少关联2D工程图", candidate.Reason);

        var blocked = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateDrawingReviewPackageAsync(
            ProjectId, [assembly.Id], "submitter", UserRole.Administrator, default));
        Assert.Contains("不能进入图纸审核", blocked.Message);
    }

    [Fact]
    public async Task DrawingReviewExcludesLinkedStandardBomDocuments()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        var standardModel = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "STD-200", "标准件模型", "STD-200.SLDPRT", DocumentKind.Part),
            "designer",
            default);
        var standardDrawing = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "STD-200", "标准件工程图", "STD-200.SLDDRW", DocumentKind.Drawing, RelatedModelDocumentId: standardModel.Id),
            "designer",
            default);
        await CheckInAsync(repository, standardModel.Id, "designer", new Dictionary<string, string?>(), 'C');
        await CheckInAsync(repository, standardDrawing.Id, "designer", new Dictionary<string, string?>(), 'D');
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.Standard, 1, "STD-200", "标准件模型", 1, "件", null, "STD-200", "W1", true)
            {
                SourceDocumentId = standardModel.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);

        var package = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);

        var item = Assert.Single(package.Items);
        Assert.Equal(model.Id, item.ModelDocumentId);
        Assert.Equal(drawing.Id, item.DrawingDocumentId);
        Assert.DoesNotContain(package.Items, candidate => candidate.ModelDocumentId == standardModel.Id || candidate.DrawingDocumentId == standardDrawing.Id);
    }

    [Fact]
    public async Task DrawingReviewExcludesDesignTreeAssemblyWithoutNonStandardBomRow()
    {
        var (repository, workflow, model, drawing) = await PrepareReviewAsync();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [], default);

        Assert.Empty(await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default));
    }

    [Fact]
    public async Task DrawingReviewDoesNotUseAssembliesOutsideNonStandardBom()
    {
        var (repository, workflow, _, _) = await PrepareReviewAsync();
        var assembly = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "A01-200", "无工程图装配体", "A01-200.SLDASM", DocumentKind.Assembly),
            "designer",
            default);
        await CheckInAsync(repository, assembly.Id, "designer", new Dictionary<string, string?>(), 'E', true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [], default);

        Assert.Empty(await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "submitter", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default));
    }

    private static async Task<(InMemoryPdmRepository Repository, PdmWorkflowService Workflow, PdmDocument Model, PdmDocument Drawing)> PrepareReviewAsync()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("submitter", UserRole.Administrator), ("designer", UserRole.Administrator), ("drawing-reviewer", UserRole.Administrator), ("cad-client", UserRole.Administrator), ("reviewer", UserRole.ProcessReviewer), ("no-department", UserRole.Administrator));
        await repository.CreateUserAsync(new(Guid.NewGuid(), "developer", "自审授权测试人员", "unused", UserRole.Administrator, true, RoleCode: "developer"), default);
        await PermissionTestUsers.Grant(repository, "Administrator", AuthorizationActions.BusinessNotifications);
        await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "manager", "机械主管", "unused", UserRole.Approver, true), default);
        var reviewUnit = await repository.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, Guid.Parse("70000000-0000-0000-0000-000000000001"), null, "DR-REVIEW", "图纸审核测试部门", OrganizationUnitKind.Department, true, 0), default);
        await repository.SetOrganizationMembershipsAsync("submitter", [reviewUnit.Id], reviewUnit.Id, default);
        await repository.SetOrganizationUnitManagersAsync(reviewUnit.Id, "manager", [], default);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        var documents = await repository.ListDocumentsAsync(ProjectId, default);
        var model = documents.Single(document => document.DrawingNumber == "A01-100" && document.Kind == DocumentKind.Assembly);
        var drawing = documents.Single(document => document.DrawingNumber == "A01-100" && document.Kind == DocumentKind.Drawing);
        var modelVersion = await CheckInAsync(repository, model.Id, "designer",
            new Dictionary<string, string?> { ["物料分类"] = "非标件" }, 'A');
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'B');
        var referenceRoot = await repository.RegisterDocumentAsync(
            new RegisterDocumentCommand(ProjectId, "REVIEW-ROOT", "审核测试根节点", "REVIEW-ROOT.SLDASM", DocumentKind.Assembly),
            "designer",
            default);
        var modelNode = new DocumentReferenceNode(
            Guid.NewGuid(), model.Id, model.DrawingNumber, model.FileName, model.Name, model.Kind, "默认", 1,
            ReferenceNodeStatus.Normal, modelVersion.Version!.Revision, "designer", []);
        await CheckInAsync(repository, referenceRoot.Id, "designer",
            new Dictionary<string, string?> { ["物料分类"] = "部件图" }, 'C', true, children: [modelNode]);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [], default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Electrical, [], default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Unclassified, [], default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "A01-100", "机架组件", 1, "件", "Q235B", null, "W1", true)
            {
                SourceDocumentId = model.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);
        return (repository, new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System), model, drawing);
    }

    /// <summary>审图节点通过后固定流转到机械主管，测试统一由「manager」批准并进入属性写回。</summary>
    private static Task<DrawingReviewPackage> ApproveAsMechanicalSupervisorAsync(PdmWorkflowService workflow, DrawingReviewPackage package) =>
        workflow.DecideDrawingReviewSupervisorAsync(package.Id,
            new DecideDrawingReviewSupervisorCommand(DrawingReviewDecision.Approve, "机械主管批准"), "manager", UserRole.Administrator, default);

    private static async Task<DocumentCheckInResult> CheckInAsync(
        InMemoryPdmRepository repository,
        Guid documentId,
        string actor,
        IReadOnlyDictionary<string, string?> properties,
        char hashCharacter,
        bool isProjectRoot = false,
        Guid? drawingReviewWritebackId = null,
        IReadOnlyList<DocumentReferenceNode>? children = null)
    {
        var sessionId = Guid.NewGuid();
        var document = await repository.CheckoutAsync(
            documentId,
            actor,
            sessionId,
            "TEST-WS",
            DateTimeOffset.UtcNow.AddMinutes(15),
            drawingReviewWritebackId,
            default);
        var root = new DocumentReferenceNode(Guid.NewGuid(), document.Id, document.DrawingNumber, document.FileName, document.Name, document.Kind, "默认", 1, ReferenceNodeStatus.Normal, document.Revision, actor, children ?? []);
        return await repository.CheckInVersionAsync(documentId, actor, sessionId, new DocumentVersionCommit(
            new StoredFile($"versions/{document.FileName}", 128, new string(hashCharacter, 64), DateTimeOffset.UtcNow),
            "测试存档",
            properties,
            new CadReferenceSnapshot(Guid.NewGuid(), ProjectId, document.Id, DateTimeOffset.UtcNow, actor, root, new string('F', 64)),
            [],
            [],
            IsProjectRoot: isProjectRoot), drawingReviewWritebackId, default);
    }

    private static DrawingReviewItem CreateReviewItem(Guid packageId, Guid modelDocumentId, Guid drawingDocumentId) => new()
    {
        Id = Guid.NewGuid(),
        PackageId = packageId,
        BomItemId = Guid.NewGuid(),
        DrawingNumber = "OTHER-001",
        Name = "其他审核中图档",
        ModelDocumentId = modelDocumentId,
        ModelVersionId = Guid.NewGuid(),
        ModelRevision = "W1",
        ModelSha256 = new string('A', 64),
        ModelCreatedBy = "designer-a",
        DrawingDocumentId = drawingDocumentId,
        DrawingVersionId = Guid.NewGuid(),
        DrawingRevision = "W1",
        DrawingSha256 = new string('B', 64),
        DrawingCreatedBy = "designer-b"
    };

    private static async Task<ReleasePackage> CreateLegacyReleasePackageAsync(InMemoryPdmRepository repository)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var package = new ReleasePackage(
            id,
            ProjectId,
            $"RP-DRAWING-{id:N}",
            ReleasePackageState.Draft,
            Guid.NewGuid(),
            string.Empty,
            string.Empty,
            [
                new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.ProcessReview, "reviewer", null, null, null, null),
                new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.Approval, "approver", null, null, null, null)
            ],
            now,
            null,
            null)
        {
            Scope = ReleaseScope.LegacyCombined,
            ChangeNumber = $"ECN-{now:yyyyMMddHHmmss}",
            ChangeReason = "图纸审核门禁测试",
            EffectiveSerialFrom = "未指定"
        };
        return await repository.CreateReleasePackageAsync(package, default);
    }

    private static async Task<ReleasePackage> CreateNonStandardLongLeadReleasePackageAsync(
        InMemoryPdmRepository repository,
        ReleasePackageState state)
    {
        var now = DateTimeOffset.UtcNow;
        var id = Guid.NewGuid();
        var item = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var package = new ReleasePackage(
            id,
            ProjectId,
            $"RP-DRAWING-LL-{id:N}",
            state,
            null,
            string.Empty,
            string.Empty,
            [new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.ProcessReview, "admin", null, null, null, null)],
            now,
            state == ReleasePackageState.Draft ? null : now,
            null)
        {
            Scope = ReleaseScope.NonStandardLongLead,
            ChangeReason = "非标件前期BOM图纸审核门禁测试",
            EffectiveSerialFrom = "未指定",
            SelectedBomItemIds = [item.Id],
            NonStandardBomSnapshot = [item with { Quantity = 0.5m }]
        };
        return await repository.CreateReleasePackageAsync(package, default);
    }

    private sealed class RecordingPublisher : IReleasePackagePublisher
    {
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources, CancellationToken cancellationToken) =>
            Task.FromResult(new ReleasePublication("C:\\PDM\\Release\\drawing-review-test", PreviewArtifacts(sources)));

        private static IReadOnlyDictionary<Guid, DocumentPreviewArtifact> PreviewArtifacts(IReadOnlyList<ReleasePreviewSource> sources) =>
            sources.ToDictionary(
                source => source.DocumentId,
                source => new DocumentPreviewArtifact(
                    source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step,
                    $".release-previews/{source.DocumentId:N}.{(source.Kind == DocumentKind.Drawing ? "pdf" : "step")}",
                    1,
                    new string('A', 64),
                    source.SourceSha256));
    }

    private sealed class UnusedFileStorage : IFileStorage
    {
        public Task<UploadSession> StartUploadAsync(Guid projectId, string fileName, long totalLength, string expectedSha256, CancellationToken cancellationToken, string? owner = null) => throw new NotSupportedException();
        public Task<UploadSession> GetUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredFile> CompleteUploadAsync(Guid sessionId, string relativeTargetPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredFile> CopyVersionAsync(Project project, StoredFile source, string relativeTargetPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<Stream> OpenReadAsync(string absolutePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> IsAvailableAsync(string location, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task VerifyStoredFileAsync(Project project, StoredFile file, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
