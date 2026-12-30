using System.Collections.Concurrent;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

[Collection("BomHeader automatic queue")]
public sealed partial class Phase1ReleaseWorkflowTests : IDisposable
{
    private readonly Xunit.Abstractions.ITestOutputHelper simulationOutput;
    public Phase1ReleaseWorkflowTests(Xunit.Abstractions.ITestOutputHelper simulationOutput) => this.simulationOutput = simulationOutput;

    [Theory]
    [InlineData(ReleaseScope.StandardFormal)]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    public async Task ResubmittedReleaseNotifiesReviewerAgainEvenWhenOriginalMessageIsRead(ReleaseScope scope)
    {
        var clock = new ReleaseNumberClock();
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(clock);
        await ConfigureApprovalWorkflowsAsync(repository);
        await repository.UpdateUserAsync("admin", "兼任工程师", UserRole.Administrator, "Administrator", ["Administrator", "Engineer"], true, default);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), clock);
        if (scope == ReleaseScope.NonStandardWithDrawing)
            await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var kind = scope == ReleaseScope.StandardFormal ? BomKind.Standard : BomKind.NonStandard;
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            scope, CurrentIds(repository, kind), "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        var task = package.ApprovalTasks.OrderBy(item => item.StepOrder).First(item => item.Decision is null);
        var first = Assert.Single(await repository.ListUserNotificationsAsync(task.Assignee, 200, default),
            item => item.Category == "ReleaseApprovalPending");
        Assert.Null(first.ReadAt);
        Assert.Equal(package.Id, first.ReleasePackageId);
        await repository.MarkUserNotificationReadAsync(first.Id, task.Assignee, clock.GetUtcNow(), default);
        await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Rejected, "修改后重提", default);

        var resubmitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(task.Id, resubmitted.ApprovalTasks.OrderBy(item => item.StepOrder).First(item => item.Decision is null).Id);
        var notices = (await repository.ListUserNotificationsAsync(task.Assignee, 200, default))
            .Where(item => item.Category == "ReleaseApprovalPending").ToArray();
        Assert.Equal(2, notices.Length);
        Assert.NotNull(notices.Single(item => item.Id == first.Id).ReadAt);
        var latest = Assert.Single(notices, item => item.ReadAt is null);
        Assert.Equal("BOM发布已重新提交审批", latest.Title);
        Assert.NotEqual(first.SourceKey, latest.SourceKey);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default));
        Assert.Equal(2, (await repository.ListUserNotificationsAsync(task.Assignee, 200, default)).Count(item => item.Category == "ReleaseApprovalPending"));
    }

    [Theory]
    [InlineData(ReleaseScope.StandardFormal)]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    [InlineData(ReleaseScope.ElectricalFormal)]
    public async Task GroupApproval_CopiesOnlyAfterAllRequiredSignatures(ReleaseScope scope)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var id = Guid.NewGuid();
        var group = new ApprovalGroup(["mechanical-supervisor", "standardization-supervisor"], true, [])
        {
            CopyOnApproval = new ApprovalCopyDelivery(["mechanical-supervisor"], "复核完成"),
            Policy = new ApprovalNodePolicy(EditBusinessNote: true),
        };
        var first = new ApprovalTask(Guid.NewGuid(), id, ApprovalStage.MainDesigner, group.Members[0], null, null, null, null)
            { StepOrder = 1, Participants = group };
        var last = first with { Id = Guid.NewGuid(), StepOrder = 2, Stage = ApprovalStage.Approval, Participants = null };
        if (scope == ReleaseScope.NonStandardWithDrawing)
            await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var kind = scope == ReleaseScope.NonStandardWithDrawing ? BomKind.NonStandard : scope == ReleaseScope.ElectricalFormal ? BomKind.Electrical : BomKind.Standard;
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            scope, CurrentIds(repository, kind), "admin", UserRole.Administrator, default);
        first = first with { ReleasePackageId = draft.Id, StepOrder = 2 };
        last = last with { ReleasePackageId = draft.Id, StepOrder = 3 };
        await repository.UpdateDraftReleasePackageAsync(draft with { ApprovalTasks = [draft.ApprovalTasks[0], first, last] }, default);
        var groupSubmitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        await ConfirmMergedDrawingsAsync(repository, groupSubmitted, group.Members[1]);
        var partial = await workflow.DecideAsync(first.Id, group.Members[1], UserRole.Approver, ApprovalDecision.Approved, "同意", default, false, "已核对");
        Assert.Null(partial.ApprovalTasks.Single(task => task.Id == first.Id).Decision);
        Assert.DoesNotContain(await repository.ListUserNotificationsAsync(group.Members[0], 200, default), notice => notice.Category == "ApprovalNodeCopy");
        await ConfirmMergedDrawingsAsync(repository, partial, group.Members[0]);
        await workflow.DecideAsync(first.Id, group.Members[0], UserRole.Approver, ApprovalDecision.Approved, "同意", default, false);
        var messages = await repository.ListUserNotificationsAsync(group.Members[0], 200, default);
        Assert.Equal("复核完成", Assert.Single(messages, notice => notice.Category == "ApprovalNodeCopy").Content);
    }

    [Fact]
    public async Task ApprovalReminderGoesOnlyToCurrentNodeAndStopsWhenAllNodesAreApproved()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var packageId = Guid.NewGuid();
        var firstTask = new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.ProcessReview, "mechanical-supervisor", null, null, null, null) { StepOrder = 1 };
        var nextTask = firstTask with { Id = Guid.NewGuid(), Assignee = "standardization-supervisor", Stage = ApprovalStage.Approval, StepOrder = 2 };
        await repository.CreateReleasePackageAsync(new(packageId, ProjectId, "RP-NOTICE-NODES", ReleasePackageState.ProcessReview,
            null, "N-V01", "E-V01", [firstTask, nextTask], DateTimeOffset.UtcNow, null, null)
            { Scope = ReleaseScope.StandardFormal, LocksDocuments = false }, default);
        await workflow.DecideAsync(firstTask.Id, firstTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "通过", default, publishImmediately: false);
        Assert.DoesNotContain(await repository.ListUserNotificationsAsync(firstTask.Assignee, 200, default), item => item.Category == "ReleaseApprovalPending");
        var notice = Assert.Single(await repository.ListUserNotificationsAsync(nextTask.Assignee, 200, default),
            item => item.Category == "ReleaseApprovalPending");
        Assert.Equal(packageId, notice.ReleasePackageId);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DecideAsync(firstTask.Id, firstTask.Assignee, UserRole.Approver,
            ApprovalDecision.Approved, "重复请求", default, publishImmediately: false));
        await workflow.DecideAsync(nextTask.Id, nextTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "通过", default, publishImmediately: false);
        Assert.Single(await repository.ListUserNotificationsAsync(nextTask.Assignee, 200, default), item => item.Category == "ReleaseApprovalPending");
    }

    private sealed class ReleaseNumberClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 19, 12, 0, 0, TimeSpan.Zero);
    }

    [Fact]
    public async Task ScopedPackageNumbersUseFourDigitsAndKeepIncreasingAfterDraftDeletion()
    {
        var clock = new ReleaseNumberClock();
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(clock);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), clock);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [], "admin", UserRole.Administrator, default));
        var first = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.EndsWith("-20261019-0001", first.Number);
        Assert.Equal(first.Number, first.ChangeNumber);
        Assert.Equal(first.Number, (await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default))
            .Single(version => version.Id == first.StandardBomVersionId).ChangeNumber);
        await repository.DeleteDraftReleasePackageAsync(first.Id, default);
        var second = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.Equal(first.Number[..^4] + "0002", second.Number);
        Assert.Equal(second.Number, second.ChangeNumber);
    }

    [Fact]
    public async Task SupplementOplLinksPersistThroughDraftChangesAndPublicationWithoutClosingIssues()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var opl = new ProjectOplService(repository, new InMemoryProjectOplRepository(), new LocalProjectOplStorage(), TimeProvider.System);
        var first = await opl.SaveAsync(ProjectId, null, new("第一项变更", "普通", "待处理", "", null, "", 0, [], null), [], "admin", UserRole.Administrator, default);
        var second = await opl.SaveAsync(ProjectId, null, new("第二项变更", "普通", "待处理", "", null, "", 0, [], null), [], "admin", UserRole.Administrator, default);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System, projectOplService: opl);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default, relatedOplIssueIds: [first.Id]));
        var formal = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        formal = await workflow.SubmitReleasePackageAsync(formal.Id, "admin", UserRole.Administrator, default);
        foreach (var task in formal.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            formal = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
        for (var iteration = 0; iteration < 2; iteration++)
        {
            var items = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
            await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items.Select(item => item with { Quantity = item.Quantity + 1 }).ToArray(), default);
            var change = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
                ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default, relatedOplIssueIds: [first.Id, second.Id, first.Id]);
            Assert.Equal(new[] { first.Id, second.Id }, change.RelatedOplIssueIds);
            change = await workflow.UpdateReleasePackageDraftAsync(change.Id, change.ChangeReason, change.SelectedBomItemIds, null,
                "admin", UserRole.Administrator, default, relatedOplIssueIds: []);
            Assert.Empty((await repository.FindReleasePackageAsync(change.Id, default))!.RelatedOplIssueIds);
            change = await workflow.UpdateReleasePackageDraftAsync(change.Id, change.ChangeReason, change.SelectedBomItemIds, null,
                "admin", UserRole.Administrator, default, relatedOplIssueIds: [first.Id, second.Id]);
            change = await workflow.UpdateReleasePackageDraftAsync(change.Id, change.ChangeReason, change.SelectedBomItemIds, null, "admin", UserRole.Administrator, default);
            Assert.Equal(new[] { first.Id, second.Id }, change.RelatedOplIssueIds);
            Assert.All((await opl.GetAsync(ProjectId, "admin", UserRole.Administrator, default)).Rows, row => Assert.Equal(iteration, row.Releases.Count));
            change = await workflow.SubmitReleasePackageAsync(change.Id, "admin", UserRole.Administrator, default);
            await Assert.ThrowsAsync<PdmConflictException>(() => workflow.UpdateReleasePackageDraftAsync(change.Id, change.ChangeReason, change.SelectedBomItemIds, null,
                "admin", UserRole.Administrator, default, relatedOplIssueIds: []));
            foreach (var task in change.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
                change = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
            Assert.Equal(ReleasePackageState.Published, change.State);
        }
        var view = await opl.GetAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.All(view.Rows, row => { Assert.Equal(2, row.Releases.Count); Assert.Equal("待处理", row.Issue.Status); Assert.All(row.Releases, release => Assert.Equal(0, release.DrawingCount)); });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewReleaseNeverExpandsAnEmptySelection(bool nullSelection)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var before = await repository.ListReleasePackagesAsync(ProjectId, default);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, nullSelection ? null : [], "admin", UserRole.Administrator, default));
        Assert.Contains("未选择不会自动发布", error.Message);
        Assert.Equal(before.Count, (await repository.ListReleasePackagesAsync(ProjectId, default)).Count);
    }

    [Fact]
    public async Task DeletionOnlySupplementRemovesOnlyExplicitlyConfirmedRows()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var seed = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First();
        var original = new[] { seed, seed with { Id = Guid.NewGuid(), DrawingNumber = "DELETE-SECOND", SourceDocumentId = null, Source = "Manual" } };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, original, default);
        Assert.True(original.Length >= 2);
        var formal = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, original.Select(item => item.Id).ToArray(), "admin", UserRole.Administrator, default);
        formal = await workflow.SubmitReleasePackageAsync(formal.Id, "admin", UserRole.Administrator, default);
        foreach (var task in formal.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            formal = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "测试批准", default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, original.Skip(2).ToArray(), default);
        var change = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardSupplement, [], "admin", UserRole.Administrator, default, confirmedRemovedBomItemIds: [original[0].Id]);
        Assert.Empty(change.SelectedBomItemIds);
        Assert.Contains(change.StandardBomSnapshot, item => item.Id == original[1].Id);
        Assert.DoesNotContain(change.StandardBomSnapshot, item => item.Id == original[0].Id);
        change = await workflow.SubmitReleasePackageAsync(change.Id, "admin", UserRole.Administrator, default);
        foreach (var task in change.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            change = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "测试批准删除范围", default);
        Assert.Equal(ReleasePackageState.Published, change.State);
        Assert.Single(change.ConfirmedRemovedBomItemIds);
    }

    [Fact]
    public async Task FrozenReleaseRejectsNewWorkVersionsInsteadOfSilentlySwitchingSources()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        var pinned = Assert.Single(package.VersionBindings!, binding => binding.Publish);
        var drawingId = pinned.DocumentId;
        Assert.Equal(1, package.DrawingDocumentCount);
        await CheckInAsync(repository, drawingId, "designer", new Dictionary<string, string?>(), 'E');
        var error = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default));
        Assert.Contains("绑定的图纸版本已变化", error.Message);
        Assert.Equal(pinned.VersionId, (await repository.FindReleasePackageAsync(package.Id, default))!.VersionBindings!.Single(item => item.DocumentId == drawingId).VersionId);
    }

    [Fact]
    public async Task PublishingSelectedAssemblyDoesNotLockOrPromoteItsUnchangedReferenceFiles()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var dependency = await repository.RegisterDocumentAsync(new(ProjectId, "READ-ONLY-REF", "引用件", "READ-ONLY-REF.SLDPRT", DocumentKind.Part), "admin", default);
        var archived = await CheckInAsync(repository, dependency.Id, "designer", new Dictionary<string, string?>(), 'C');
        var child = new DocumentReferenceNode(Guid.NewGuid(), dependency.Id, "selected/ref", dependency.FileName, dependency.Name,
            dependency.Kind, "默认", 1, ReferenceNodeStatus.Normal, archived.Version!.Revision, null, []);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, modelChildren: [child]);
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        var binding = package.VersionBindings!.Single(item => item.DocumentId == dependency.Id);
        Assert.False(binding.Publish); Assert.False(binding.RequiresPromotion);
        Assert.Equal(1, package.DrawingDocumentCount);
        var drawing = Assert.Single(package.VersionBindings!, binding => binding.Publish);
        var modelId = package.NonStandardBomSnapshot.Single().SourceDocumentId!.Value;
        await CheckInAsync(repository, modelId, "designer", new Dictionary<string, string?> { ["物料分类"] = "非标件" }, 'F');
        var candidate = Assert.Single(await workflow.ListDrawingReviewCandidatesAsync(ProjectId, "admin", UserRole.Administrator, default),
            item => item.DrawingDocumentId == drawing.DocumentId);
        Assert.True(candidate.CurrentDrawingApproved);
        var dependencyVersions = (await repository.ListDocumentVersionsAsync(dependency.Id, default)).Count;
        var editSession = Guid.NewGuid();
        await repository.CheckoutAsync(dependency.Id, "other-designer", editSession, "QA", DateTimeOffset.UtcNow.AddMinutes(10), null, default);
        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
        var untouched = (await repository.FindDocumentAsync(dependency.Id, default))!;
        Assert.Equal("other-designer", untouched.CheckedOutBy);
        Assert.NotEqual(DocumentLifecycleState.InReview, untouched.State);
        Assert.Equal(dependencyVersions, (await repository.ListDocumentVersionsAsync(dependency.Id, default)).Count);
        Assert.Contains(await repository.ListReleaseReferenceSourcesAsync(package.Id, default), source => source.SourceVersionId == binding.VersionId);
        foreach (var task in submitted.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
        {
            await ConfirmMergedDrawingsAsync(repository, submitted);
            submitted = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "测试图纸发布", default);
        }
        Assert.Equal(ReleasePackageState.Published, submitted.State);
        Assert.DoesNotContain(await repository.ListDocumentVersionsAsync(modelId, default), version => version.ReleasePackageId == submitted.Id);
    }

    private static Guid[] CurrentIds(InMemoryPdmRepository repository, BomKind kind) =>
        repository.GetBomAsync(ProjectId, kind, default).GetAwaiter().GetResult()
            .Where(item => !item.IsManuallyExcluded && !item.IsPendingRemoval && item.ReleaseConfirmation is null).Select(item => item.Id).ToArray();

    private static readonly Guid ProjectId = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly string previewTestRoot = Path.Combine(Path.GetTempPath(), "pdm-release-preview-test", Guid.NewGuid().ToString("N"));

    private void UseTemporaryPreviewVault(InMemoryPdmRepository repository)
    {
        var projects = (ConcurrentDictionary<Guid, Project>)typeof(InMemoryPdmRepository)
            .GetField("projects", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(repository)!;
        projects[ProjectId] = projects[ProjectId] with { VaultLocation = previewTestRoot, ReleaseLocation = Path.Combine(previewTestRoot, "release") };
    }

    public void Dispose()
    {
        if (Directory.Exists(previewTestRoot)) Directory.Delete(previewTestRoot, true);
    }

    [Fact]
    public async Task WearPartBom_CollectsMarkedItemsAcrossCategoriesAndKeepsTheirOriginalBomKinds()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var standard = await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
            [new BomItemInput(1, "STD-WEAR", "标准易损件", 2, "001", null, "M1", "W1", true, IsWearPart: true)],
            "admin", UserRole.Administrator, default);
        var nonStandard = await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
            [new BomItemInput(1, "NST-WEAR", "非标易损件", 1, "001", "6061", null, "W1", true, IsWearPart: true)],
            "admin", UserRole.Administrator, default);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "ELE-NORMAL", "普通电气件", 1, "001", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);

        var wearParts = await workflow.GetWearPartBomAsync(ProjectId, "admin", UserRole.Administrator, default);

        Assert.Equal(2, wearParts.Count);
        Assert.Contains(wearParts, item => item.Id == Assert.Single(standard).Id && item.Kind == BomKind.Standard && item.Source == "Manual");
        Assert.Contains(wearParts, item => item.Id == Assert.Single(nonStandard).Id && item.Kind == BomKind.NonStandard && item.Source == "Manual");
        Assert.DoesNotContain(wearParts, item => item.DrawingNumber == "ELE-NORMAL");
        Assert.True(Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).IsWearPart);
        Assert.True(Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).IsWearPart);
    }

    [Fact]
    public async Task NoPublish_KeepsBomItemVisibleAndCanRestorePublishing()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var item = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Standard, 1, "STD-001", "公共标准件", 2, "001", null, "M1", "W1", true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item], default);

        var excluded = await workflow.SetBomReleaseExclusionAsync(
            ProjectId, new([item.Id], true, "其他项目已发布"), "admin", UserRole.Administrator, default);

        var excludedItem = Assert.Single(excluded, candidate => candidate.Id == item.Id);
        Assert.True(excludedItem.IsReleaseExcluded);
        Assert.Equal("其他项目已发布", excludedItem.ReleaseExclusionReason);
        Assert.Empty(Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default), version => version.State == BomVersionState.Draft).Items);

        var restored = await workflow.SetBomReleaseExclusionAsync(
            ProjectId, new([item.Id], false), "admin", UserRole.Administrator, default);

        var restoredItem = Assert.Single(restored, candidate => candidate.Id == item.Id);
        Assert.False(restoredItem.IsReleaseExcluded);
        Assert.Null(restoredItem.ReleaseExclusionReason);
        Assert.Contains(Assert.Single(await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default), version => version.State == BomVersionState.Draft).Items, candidate => candidate.Id == item.Id);
    }

    [Fact]
    public async Task ApprovalChain_QueuesPreparedImmutablePackageForBackgroundPublication()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var electrical = new[]
        {
            new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)
        };
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical, electrical, "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);

        Assert.Equal(ReleasePackageState.Draft, package.State);
        Assert.NotEmpty(package.MechanicalBomSnapshot);
        Assert.Single(package.ElectricalBomSnapshot);
        Assert.Equal(1, publisher.PrepareCalls);

        var statesBeforeSubmit = (await repository.ListDocumentsAsync(ProjectId, default)).ToDictionary(document => document.Id, document => document.State);
        static IEnumerable<Guid> TreeDocumentIds(DocumentReferenceNode node)
        {
            if (node.DocumentId.HasValue) yield return node.DocumentId.Value;
            foreach (var child in node.Children) foreach (var id in TreeDocumentIds(child)) yield return id;
        }
        var promotedIds = package.VersionBindings is null
            ? TreeDocumentIds((await repository.GetReferenceTreeAsync(ProjectId, default))!).ToHashSet()
            : package.VersionBindings.Where(binding => binding.Publish && binding.RequiresPromotion).Select(binding => binding.DocumentId).ToHashSet();
        Assert.NotEmpty(promotedIds);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(ReleasePackageState.ProcessReview, package.State);
        Assert.Equal(1, publisher.ValidateCalls);
        Assert.All(await repository.ListDocumentsAsync(ProjectId, default), document =>
            Assert.Equal(promotedIds.Contains(document.Id) ? DocumentLifecycleState.InReview : statesBeforeSubmit[document.Id], document.State));

        var processTask = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview);
        package = await workflow.DecideAsync(processTask.Id, processTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "工艺可行", default);
        Assert.Equal(ReleasePackageState.Approval, package.State);
        Assert.Equal(0, publisher.PublishCalls);

        var approvalTask = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval);
        package = await workflow.DecideAsync(approvalTask.Id, approvalTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "批准发布", default, publishImmediately: false);
        Assert.Equal(ReleasePackageState.Publishing, package.State);
        Assert.Equal(0, publisher.PublishCalls);

        package = await workflow.ResumePublishAsync(package.Id, default);
        Assert.Equal(ReleasePackageState.Published, package.State);
        Assert.Equal(1, publisher.PublishCalls);
        Assert.NotEmpty(publisher.PreviewSources);
        Assert.Equal("C:\\PDM\\Release\\package", package.PublishedPath);
        Assert.All(await repository.ListDocumentsAsync(ProjectId, default), document => Assert.Equal(DocumentLifecycleState.Released, document.State));
        foreach (var source in publisher.PreviewSources)
        {
            var released = (await repository.ListDocumentVersionsAsync(source.DocumentId, default))
                .Single(version => version.Status == DocumentVersionStatus.Released);
            Assert.Equal(source.Kind == DocumentKind.Drawing ? new string('F', 64) : source.SourceSha256,
                released.Preview?.SourceSha256);
            Assert.Equal(source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step, released.Preview?.Format);
        }
    }

    /// <summary>转图失败不再阻断发布：发布照常完成，转图转为后台单独事项并可补挂到正式版本。</summary>
    [Fact]
    public async Task PublishSucceedsWhenPreviewConversionFailsAndQueuesPreviewRetry()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher { PreviewError = "Access to the path '170837DFM-16-50-P-A-GF-111.SLDPRT' is denied." };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        var processTask = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview);
        package = await workflow.DecideAsync(processTask.Id, processTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "工艺可行", default);
        var approvalTask = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval);
        package = await workflow.DecideAsync(approvalTask.Id, approvalTask.Assignee, UserRole.Approver, ApprovalDecision.Approved, "批准发布", default);

        // 发布没有被转图失败卡住，转图单独排队并记录原因。
        Assert.Equal(ReleasePackageState.Published, package.State);
        Assert.Equal(ReleasePreviewState.Pending, package.PreviewState);
        Assert.Contains("is denied", package.PreviewError);
        Assert.Equal(0, package.PreviewAttempts);
        Assert.Contains(await repository.ListReleasePackagesAwaitingPreviewAsync(ReleasePreviewService.MaxAttempts, 10, default),
            item => item.Id == package.Id);
        // 后台重试转图时发布包已经是"已发布"，同样要能取到转图源清单（此前只允许"发布中"，导致后台重试永远失败）。
        var retrySources = await repository.ListReleasePreviewSourcesAsync(package.Id, default);
        Assert.Equal(publisher.PreviewSources.Count, retrySources.Count);
        foreach (var source in publisher.PreviewSources)
        {
            var released = (await repository.ListDocumentVersionsAsync(source.DocumentId, default))
                .Single(version => version.Status == DocumentVersionStatus.Released);
            Assert.Null(released.Preview);
        }

        // 后台转图完成后把 STEP/PDF 补挂到正式版本，并结束排队状态。
        var artifacts = publisher.PreviewSources.ToDictionary(
            source => source.DocumentId,
            source => new DocumentPreviewArtifact(
                source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step,
                $".release-previews/{source.DocumentId:N}.{(source.Kind == DocumentKind.Drawing ? "pdf" : "step")}",
                1,
                new string('B', 64),
                source.Kind == DocumentKind.Drawing ? new string('F', 64) : source.SourceSha256));
        var attached = await repository.AttachReleasePreviewArtifactsAsync(package.Id, artifacts, default);
        Assert.Equal(artifacts.Count, attached.Count);
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Succeeded, null, 1, TimeProvider.System.GetUtcNow(), default);
        Assert.Empty(await repository.ListReleasePackagesAwaitingPreviewAsync(ReleasePreviewService.MaxAttempts, 10, default));
        foreach (var source in publisher.PreviewSources)
        {
            var released = (await repository.ListDocumentVersionsAsync(source.DocumentId, default))
                .Single(version => version.Status == DocumentVersionStatus.Released);
            Assert.Equal(source.Kind == DocumentKind.Drawing ? new string('F', 64) : source.SourceSha256,
                released.Preview?.SourceSha256);
        }
    }

    /// <summary>
    /// 服务重启/整批运行超时会打断转图（OperationCanceledException）：必须落回"待转图"重新排队，
    /// 否则发布面板会一直停在"转换中"并显示上一次的旧错误。
    /// </summary>
    [Fact]
    public async Task InterruptedPreviewRun_IsRequeuedInsteadOfStuckRunning()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        UseTemporaryPreviewVault(repository);
        var publisher = new RecordingPublisher { PreviewError = "转图服务器未生成图档的预览文件。" };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);
        Assert.Equal(ReleasePreviewState.Pending, package.PreviewState);

        var service = new ReleasePreviewService(repository, new CanceledPreviewConverter(), TimeProvider.System);
        var interrupted = await Record.ExceptionAsync(() => service.ProcessAsync(package, default));
        var requeued = await repository.FindReleasePackageAsync(package.Id, default);
        Assert.IsType<OperationCanceledException>(interrupted);
        Assert.Equal(ReleasePreviewState.Pending, requeued!.PreviewState);
        Assert.Contains("转图处理被中断（服务停止或整批运行超时），已重新排队", requeued.PreviewError);
        // 打断不是转换本身失败，不消耗重试次数，后台可以继续排队处理。
        Assert.Equal(0, requeued.PreviewAttempts);
        Assert.Contains(await repository.ListReleasePackagesAwaitingPreviewAsync(ReleasePreviewService.MaxAttempts, 10, default),
            item => item.Id == package.Id);
    }

    /// <summary>图纸转出明细：逐项给出成功/失败与失败原因，失败项可单项重试且不影响同包其它文件。</summary>
    [Fact]
    public async Task PreviewItemsExposePerItemStatusAndSingleItemRetry()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        UseTemporaryPreviewVault(repository);
        var publisher = new RecordingPublisher { PreviewOnlyDrawings = true, PreviewError = "SolidWorks转换进程失败：SolidWorks打开A01-100.SLDPRT失败。" };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var documents = (ConcurrentDictionary<Guid, PdmDocument>)typeof(InMemoryPdmRepository).GetField("documents", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        var model = documents.Values.Single(item => item.DrawingNumber == "A01-100" && item.Kind == DocumentKind.Assembly);
        documents[model.Id] = model with { Kind = DocumentKind.Part, FileName = "A01-100.SLDPRT" };
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);

        var converter = new RecordingPreviewConverter(TimeProvider.System);
        var service = new ReleasePreviewService(repository, converter, TimeProvider.System);
        var items = await service.ListItemsAsync(package.Id, default);

        // 工程图转成功(PDF)，模型转失败(STEP)，失败原因逐项可见。
        var drawingItem = items.Single(item => item.Kind == DocumentKind.Drawing);
        var modelItem = items.Single(item => item.Kind == DocumentKind.Part);
        Assert.True(drawingItem.Succeeded);
        Assert.Equal(DocumentPreviewFormat.Pdf, drawingItem.Format);
        Assert.False(modelItem.Succeeded);
        Assert.Equal(DocumentPreviewFormat.Step, modelItem.Format);
        Assert.Contains("SolidWorks打开A01-100.SLDPRT失败", modelItem.Error);

        // 转换中不能把上一次的失败原因当成本次结果展示。
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Running, package.PreviewError, 1, TimeProvider.System.GetUtcNow(), default);
        Assert.Equal("正在转换…", (await service.ListItemsAsync(package.Id, default)).Single(item => !item.Succeeded).Error);

        // 单项重试：只转该图档，必须保留同包其它已转好的预览。
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Failed, "SolidWorks转换进程失败。", 1, TimeProvider.System.GetUtcNow(), default);
        var retried = await service.RetryItemAsync(package.Id, modelItem.DocumentId, "admin", default);
        Assert.True(retried.Succeeded);
        Assert.True(converter.LastKeepExistingPreviews);
        Assert.Equal([modelItem.DocumentId], converter.LastDocumentIds);
        Assert.Equal(ReleasePreviewState.Succeeded, (await repository.FindReleasePackageAsync(package.Id, default))!.PreviewState);
        Assert.All(await service.ListItemsAsync(package.Id, default), item => Assert.True(item.Succeeded));

        // 不在本次转图范围内的图档不能单项重试。
        var outside = await Assert.ThrowsAsync<PdmRuleException>(() => service.RetryItemAsync(package.Id, Guid.NewGuid(), "admin", default));
        Assert.Contains("不在本次转图范围内", outside.Message);

        // 批量重试：多个图档合成一次转换请求（引用树只下发、只解析一次）。
        var batchIds = (await service.ListItemsAsync(package.Id, default)).Select(item => item.DocumentId).ToArray();
        var batch = await service.RetryItemsAsync(package.Id, batchIds, "admin", default);
        Assert.Equal([modelItem.DocumentId], converter.LastDocumentIds); // 已校验成功的产物只补投放，不重复转换。
        Assert.True(converter.LastKeepExistingPreviews);
        Assert.All(batch, item => Assert.True(item.Succeeded));
        var emptyBatch = await Assert.ThrowsAsync<PdmRuleException>(() => service.RetryItemsAsync(package.Id, [Guid.NewGuid()], "admin", default));
        Assert.Contains("不在本次转图范围内", emptyBatch.Message);
    }

    [Fact]
    public async Task PreviewPartialFailurePersistsSuccessAndReportsOnlyTheFailedDocument()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        UseTemporaryPreviewVault(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher { PreviewError = "尚未转换" }, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var documents = (ConcurrentDictionary<Guid, PdmDocument>)typeof(InMemoryPdmRepository).GetField("documents", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        var model = documents.Values.Single(item => item.DrawingNumber == "A01-100" && item.Kind == DocumentKind.Assembly);
        documents[model.Id] = model with { Kind = DocumentKind.Part, FileName = "A01-100.SLDPRT" };
        var package = await workflow.CreateReleasePackageAsync(ProjectId, null, $"RP-PARTIAL-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);
        var sources = await repository.ListReleasePreviewSourcesAsync(package.Id, default);
        Assert.True(sources.Count > 1);
        var failed = sources.First(source => !source.AlreadyReleased);
        var converter = new RecordingPreviewConverter(TimeProvider.System) { FailDocumentId = failed.DocumentId };
        var service = new ReleasePreviewService(repository, converter, TimeProvider.System);
        Assert.False(await service.ProcessAsync(package, default));
        var items = await service.ListItemsAsync(package.Id, default);
        Assert.Single(items, item => !item.Succeeded);
        Assert.Equal("自动恢复后仍失败，请检查嵌入对象。", items.Single(item => !item.Succeeded).Error);
        Assert.All(items.Where(item => item.Succeeded), item => Assert.Null(item.Error));

        var retry = await service.RetryItemAsync(package.Id, failed.DocumentId, "admin", default);
        Assert.False(retry.Succeeded);
        Assert.Equal("自动恢复后仍失败，请检查嵌入对象。", retry.Error);
        Assert.Single(await service.ListItemsAsync(package.Id, default), item => !item.Succeeded);

        converter.FailDocumentId = null;
        Assert.True(await service.ProcessAsync((await repository.FindReleasePackageAsync(package.Id, default))!, default));
        Assert.Equal([failed.DocumentId], converter.LastDocumentIds);
        Assert.All(await service.ListItemsAsync(package.Id, default), item => Assert.True(item.Succeeded));
    }

    /// <summary>转出明细可按发布包筛选：只返回指定发布包的明细。</summary>
    [Fact]
    public async Task PreviewItemsCanBeFilteredByReleasePackage()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher { PreviewOnlyDrawings = true, PreviewError = "转图失败。" };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);

        var service = new ReleasePreviewService(repository, new RecordingPreviewConverter(TimeProvider.System), TimeProvider.System);
        var all = await service.ListProjectItemsAsync(ProjectId, null, default);
        Assert.NotEmpty(all);
        Assert.All(all, item => Assert.Equal(package.Id, item.ReleasePackageId));

        var filtered = await service.ListProjectItemsAsync(ProjectId, package.Id, default);
        Assert.Equal(all.Count, filtered.Count);

        var other = Guid.NewGuid();
        Assert.Empty(await service.ListProjectItemsAsync(ProjectId, other, default));
    }

    /// <summary>服务重启后要把停在"转换中"的转图任务重新排队，避免永久卡住。</summary>
    [Fact]
    public async Task PreviewScope_ExcludesAssembliesAndKeepsDrawingPdf()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);

        // 装配体不转 STEP；仅转换非标件关联的 2D 工程图，其他零件与图纸不转。
        var sources = await repository.ListReleasePreviewSourcesAsync(package.Id, default);
        Assert.Single(sources);
        Assert.DoesNotContain(sources, source => source.Kind == DocumentKind.Assembly);
        Assert.Contains(sources, source => source.DrawingNumber == "A01-100" && source.Kind == DocumentKind.Drawing);
        Assert.DoesNotContain(sources, source => source.DrawingNumber is "A01-200" or "A01-300" or "A01-101" or "A01-102");
        Assert.Equal(publisher.PreviewSources.Select(source => source.DocumentId).OrderBy(id => id), sources.Select(source => source.DocumentId).OrderBy(id => id));
        // 非标件的2D工程图随发布一起转正式版本，转图生成的PDF才有正式版本可以挂。
        var drawing = (await repository.ListDocumentsAsync(ProjectId, default))
            .Single(document => document.DrawingNumber == "A01-100" && document.Kind == DocumentKind.Drawing);
        Assert.Equal(DocumentLifecycleState.Released, drawing.State);

        // 发布后新签入的工作文件不能混入该发布包的后台重试输入。
        var outsideDocument = (await repository.ListDocumentsAsync(ProjectId, default))
            .Single(document => document.DrawingNumber == "A01-101");
        await CheckInAsync(repository, outsideDocument.Id, "designer", new Dictionary<string, string?>(), 'B');
        Assert.DoesNotContain(await repository.ListReleaseReferenceSourcesAsync(package.Id, default),
            source => source.DocumentId == outsideDocument.Id);
        Assert.DoesNotContain(await repository.ListReleasePreviewSourcesAsync(package.Id, default),
            source => source.DocumentId == outsideDocument.Id);
    }

    /// <summary>服务重启后要把停在"转换中"的转图任务重新排队，避免永久卡住。</summary>
    [Fact]
    public async Task PublishingArchivesDeliverablesIntoMechanicalReleaseFolder()
    {
        var root = Path.Combine(Path.GetTempPath(), "pdm-release-archive-flow-test", Guid.NewGuid().ToString("N"));
        var publishedPath = Path.Combine(root, "RP-ARCHIVE");
        try
        {
            Directory.CreateDirectory(publishedPath);
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "nonstandard-parts-bom.xlsx"), "bom");
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "7080113.00-01.step"), "step");
            await File.WriteAllTextAsync(Path.Combine(publishedPath, "manifest.json"), "{\"files\":[\"nonstandard-parts-bom.xlsx\",\"7080113.00-01.step\"]}");
            await ReleaseDeliveryFiles.WriteChecksumsAsync(publishedPath, default);

            var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
            var projectFiles = new InMemoryProjectFileRepository(TimeProvider.System);
            var publisher = new RecordingPublisher { PublishedPath = publishedPath };
            var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System,
                releaseDeliveryArchive: new ReleaseDeliveryArchiveService(repository, projectFiles, TimeProvider.System));
            foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
                await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
            await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
            await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
                [new BomItemInput(1, "EL-001", "光电传感器", 4, "件", null, "M18 PNP", "A", true)], "admin", UserRole.Administrator, default);

            var package = await workflow.CreateReleasePackageAsync(
                ProjectId, null, $"RP-TEST-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
            package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
            package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
                "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺可行", default);
            package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
                "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);

            // 发布成品自动汇总到"机械发布"，过程文件（manifest/checksums）不归档。
            var releaseFolder = await repository.FindProjectFolderByKeyAsync(ProjectId, "mechanical.release", default);
            Assert.NotNull(releaseFolder);
            var archived = await projectFiles.ListAsync(releaseFolder!.RootProjectId, releaseFolder.Id, false, default);
            Assert.Equal(["7080113.00-01.step", "nonstandard-parts-bom.xlsx"], archived.Select(item => item.FileName).OrderBy(name => name).ToArray());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    /// <summary>服务重启后要把停在"转换中"的转图任务重新排队，避免永久卡住。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestartRecovery_RequeuesPreviewRunsStuckInRunning(bool legacy)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var cutoff = TimeProvider.System.GetUtcNow();
        var stuck = new ReleasePackage(Guid.NewGuid(), ProjectId, $"RP-{Guid.NewGuid():N}", ReleasePackageState.Published,
            null, string.Empty, string.Empty, [], TimeProvider.System.GetUtcNow(), TimeProvider.System.GetUtcNow(), null)
        {
            Scope = ReleaseScope.NonStandardWithDrawing,
            PreviewState = ReleasePreviewState.Running,
            PreviewUpdatedAt = legacy ? null : cutoff.AddSeconds(-1),
            PreviewError = "调用转图服务器超过60分钟，已终止本次发布转换。",
            PreviewAttempts = 4,
        };
        await repository.CreateReleasePackageAsync(stuck, default);

        Assert.Equal(1, await repository.RecoverInterruptedPreviewRunsAsync("转图处理被服务重启打断，已重新排队。", cutoff, default));
        Assert.Equal(0, await repository.RecoverInterruptedPreviewRunsAsync("重复检查", cutoff, default));
        var recovered = await repository.FindReleasePackageAsync(stuck.Id, default);
        Assert.Equal(ReleasePreviewState.Pending, recovered!.PreviewState);
        Assert.Equal("转图处理被服务重启打断，已重新排队。", recovered.PreviewError);
        Assert.Equal(4, recovered.PreviewAttempts);
        Assert.Contains(await repository.ListReleasePackagesAwaitingPreviewAsync(ReleasePreviewService.MaxAttempts, 10, default),
            item => item.Id == stuck.Id);

        // 首次更新已提交但回执丢失时，重试也不能把本进程刚接手的同一个发布包再次排队。
        var active = await repository.MarkReleasePreviewStateAsync(stuck.Id, ReleasePreviewState.Running,
            null, recovered.PreviewAttempts, legacy ? cutoff : cutoff.AddSeconds(1), default);
        Assert.Equal(0, await repository.RecoverInterruptedPreviewRunsAsync("再次重试", cutoff, default));
        Assert.Equal(active, await repository.FindReleasePackageAsync(stuck.Id, default));
    }

    [Fact]
    public async Task RestartRecovery_ClosesFailedPublicationPreviewWithoutRequeue()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var now = DateTimeOffset.UtcNow;
        var package = new ReleasePackage(Guid.NewGuid(), ProjectId, $"RP-{Guid.NewGuid():N}", ReleasePackageState.PublishFailed,
            null, string.Empty, string.Empty, [], now.AddDays(-1), null, null)
        {
            PreviewState = ReleasePreviewState.Running,
            PreviewUpdatedAt = now.AddMinutes(-20),
            PublishError = "数据库超时",
            Scope = ReleaseScope.NonStandardWithDrawing,
        };
        await repository.CreateReleasePackageAsync(package, default);

        Assert.Equal(1, await repository.RecoverInterruptedPreviewRunsAsync("已重新排队", now, default));
        var recovered = (await repository.FindReleasePackageAsync(package.Id, default))!;
        Assert.Equal(ReleasePackageState.PublishFailed, recovered.State);
        Assert.Equal(ReleasePreviewState.Failed, recovered.PreviewState);
        Assert.Equal(package.PublishError, recovered.PublishError);
        Assert.Equal(0, await repository.RecoverInterruptedPreviewRunsAsync("重复恢复", now, default));
    }

    [Fact]
    public async Task CurrentApprovalAssignee_RequiresProjectApprovalAndCanRejectWithReleaseOnly()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("designer", UserRole.Engineer));
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var packageId = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.MainDesigner, "designer", null, null, null, null)
        {
            StepOrder = 1,
            StepName = "主设审核"
        };
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            packageId, ProjectId, "RP-ASSIGNEE", ReleasePackageState.ProcessReview, Guid.NewGuid(), "W1", "W1",
            [task], DateTimeOffset.UtcNow, null, null), default);

        await PermissionTestUsers.Revoke(repository, "Engineer", PermissionCodes.ApprovalDecide);
        await PermissionTestUsers.Revoke(repository, "Engineer", PermissionCodes.ReleaseNodeApprove);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.DecideAsync(task.Id, "designer", UserRole.Engineer, ApprovalDecision.Rejected, "退回修改", default));
        await PermissionTestUsers.Grant(repository, "Engineer", PermissionCodes.ReleaseNodeApprove);
        Assert.False(await WorkflowApprovalPolicy.CanAsync(repository, ProjectId, "designer", PermissionCodes.MaterialCodeApprove, default));
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.DecideAsync(task.Id, "designer", UserRole.Engineer, ApprovalDecision.Rejected, null, default));
        var rejected = await workflow.DecideAsync(task.Id, "designer", UserRole.Engineer, ApprovalDecision.Rejected, "退回修改", default);

        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        Assert.Equal(ApprovalDecision.Rejected, Assert.Single(rejected.ApprovalTasks).Decision);
        var notification = Assert.Single(await repository.ListUserNotificationsAsync("designer", 20, default));
        Assert.Equal("BOM发布审批已退回", notification.Title);
        Assert.Contains("退回修改", notification.Content);
        Assert.Null(notification.ReadAt);
    }

    [Fact]
    public async Task CurrentApprovalAssignee_CanTransferToEligibleProjectApprover()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("designer", UserRole.Engineer));
        await PermissionTestUsers.Grant(repository, "Engineer", PermissionCodes.ReleaseNodeApprove);
        await PermissionTestUsers.Grant(repository, "Approver", PermissionCodes.ReleaseNodeApprove);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await repository.CreateUserAsync(new UserAccount(
            Guid.NewGuid(), "transfer-approver", "转交审批人", "unused", UserRole.Approver, true), default);
        var packageId = Guid.NewGuid();
        var task = new ApprovalTask(Guid.NewGuid(), packageId, ApprovalStage.MainDesigner, "designer", null, null, null, null)
        {
            StepOrder = 1,
            StepName = "主设审核"
        };
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            packageId, ProjectId, "RP-TRANSFER", ReleasePackageState.ProcessReview, Guid.NewGuid(), "W1", "W1",
            [task], DateTimeOffset.UtcNow, null, null), default);

        var candidates = await workflow.ListApprovalTransferCandidatesAsync(task.Id, "designer", default);
        var transferred = await workflow.TransferApprovalAsync(task.Id, "designer", "transfer-approver", "工作调整", default);

        Assert.Contains(candidates, candidate => candidate.Username == "transfer-approver" && candidate.DisplayName == "转交审批人");
        Assert.Equal("transfer-approver", Assert.Single(transferred.ApprovalTasks).Assignee);
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            repository.TransferApprovalAsync(task.Id, "designer", "another-approver", default));
    }

    [Fact]
    public async Task MechanicalBomPublishingUsesExplicitGrantAndRevocation()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var project = Assert.Single(await repository.ListProjectsAsync(default));
        await repository.SetMainProjectStaffingAsync(project.Id, new("engineer", [], ["engineer"]), "admin", default);
        await PermissionTestUsers.Scope(repository, "Engineer", PermissionCodes.ReleaseManage, "company");
        await PermissionTestUsers.Revoke(repository, "Engineer", "release.mechanical");
        Task<ReleasePackage> Create() => workflow.CreateScopedReleasePackageAsync(project.Id, null, "", "", "", "未指定", null,
            ReleaseScope.StandardLongLead, [], "engineer", UserRole.Administrator, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Create);
        await PermissionTestUsers.Scope(repository, "Engineer", "release.mechanical", "company");
        await Assert.ThrowsAsync<PdmRuleException>(Create); // 授权通过后仍拒绝空发布范围。
        await PermissionTestUsers.Revoke(repository, "Engineer", "release.mechanical");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Create);
    }
    [Fact]
    public async Task LegacyReleasePackage_AllowsUnclassifiedSourceItemsOutsideReleaseSnapshot()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-PENDING-SOURCE", "测试电气物料", 1, "件", null, "M18", "A", true)],
            "admin", UserRole.Administrator, default);
        var pendingId = Guid.NewGuid();
        await repository.ReplaceBomAsync(ProjectId, BomKind.Unclassified,
        [
            new BomItem(pendingId, ProjectId, BomKind.Unclassified, 1, "PENDING-001", "待分类物料", 1, "个", null, null, "W1", false)
            {
                SourceDocumentId = Guid.NewGuid(),
                Source = "Auto",
                IsPendingClassification = true
            }
        ], default);

        var draft = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-PENDING-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);

        Assert.Equal(ReleasePackageState.Draft, draft.State);
        Assert.Equal(ReleasePackageState.ProcessReview, submitted.State);
        Assert.DoesNotContain(submitted.MechanicalBomSnapshot, item => item.Id == pendingId);
        Assert.Equal(pendingId, Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default)).Id);
    }

    [Fact]
    public async Task ReleasePackage_AllowsDrawingSourceMismatchAndPendingWritebackAsReminder()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var nonStandard = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        Assert.NotEmpty(nonStandard);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, nonStandard.Select(item => item with
        {
            ReconciliationStatus = "ManualOverrideMismatch",
            ReconciliationNote = "BOM维护值与最新图档源数据不一致：型号。",
            PropertyWritebackStatus = CadPropertyWritebackStatus.Pending
        }).ToArray(), default);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-REMINDER", "提醒不阻断测试", 1, "件", null, "M18", "A", true)],
            "admin", UserRole.Administrator, default);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-REMINDER-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);

        Assert.Equal(ReleasePackageState.Draft, package.State);
        Assert.Contains(package.NonStandardBomSnapshot, item =>
            item.ReconciliationStatus == "ManualOverrideMismatch"
            && item.PropertyWritebackStatus == CadPropertyWritebackStatus.Pending);
    }

    [Fact]
    public async Task ApprovalLifecycle_RejectWithdrawWhereUsedAndObsolete_AreControlled()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-002", "接近开关", 2, "件", null, "M12", "A", true)],
            "admin", UserRole.Administrator, default);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-CONTROL-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);

        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        var statesBeforeReview = (await repository.ListDocumentsAsync(ProjectId, default)).ToDictionary(document => document.Id,
            document => document.State == DocumentLifecycleState.InReview ? DocumentLifecycleState.Work : document.State);
        var review = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview);
        package = await workflow.DecideAsync(review.Id, review.Assignee, UserRole.Approver, ApprovalDecision.Rejected, "结构需修改", default);
        Assert.Equal(ReleasePackageState.Rejected, package.State);
        Assert.All(await repository.ListDocumentsAsync(ProjectId, default), document => Assert.Equal(statesBeforeReview[document.Id], document.State));

        // 退回后BOM可能已被修改，此时允许直接从“已退回”撤回为草稿：重新绑定当前BOM后再提交或删除重建。
        var reopened = await workflow.WithdrawReleasePackageAsync(package.Id, "admin", UserRole.Administrator, "退回后重新编辑", default);
        Assert.Equal(ReleasePackageState.Draft, reopened.State);
        Assert.All(reopened.ApprovalTasks, task => Assert.Null(task.Decision));
        Assert.DoesNotContain(await repository.ListBomVersionsAsync(ProjectId, null, default), version => version.State == BomVersionState.InReview);
        Assert.All(await repository.ListDocumentsAsync(ProjectId, default), document => Assert.Equal(statesBeforeReview[document.Id], document.State));

        package = await workflow.SubmitReleasePackageAsync(reopened.Id, "admin", UserRole.Administrator, default);
        package = await workflow.WithdrawReleasePackageAsync(package.Id, "admin", UserRole.Administrator, "补充材料", default);
        Assert.Equal(ReleasePackageState.Draft, package.State);
        Assert.All(await repository.ListDocumentsAsync(ProjectId, default), document => Assert.Equal(statesBeforeReview[document.Id], document.State));

        var root = await repository.GetReferenceTreeAsync(ProjectId, default);
        var childId = root!.Children.Select(child => child.DocumentId).First(id => id.HasValue)!.Value;
        Assert.NotEmpty(await workflow.ListWhereUsedAsync(childId, "admin", UserRole.Administrator, default));

        await PermissionTestUsers.Scope(repository, "Administrator", ProductionMobilePermissions.Obsolete, "company");
        var obsolete = await workflow.ObsoleteDocumentAsync(childId, "admin", UserRole.Administrator, "零件停用", default);
        Assert.Equal(DocumentLifecycleState.Obsolete, obsolete.State);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.CheckoutAsync(childId, "admin", UserRole.Administrator, default));
    }

    [Fact]
    public async Task EmptyBom_IsAutomaticallyTreatedAsNoSuchMaterials()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);

        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-CLEAR", "待删除电气件", 1, "件", null, null, "W1", true)],
            "admin", UserRole.Administrator, default);
        var cleared = await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical, [], "admin", UserRole.Administrator, default);
        Assert.Empty(cleared);
        Assert.Empty(await repository.GetBomAsync(ProjectId, BomKind.Electrical, default));
        Assert.DoesNotContain(await repository.GetBomEmptyDeclarationsAsync(ProjectId, default), declaration => declaration.DeclaredEmpty);

        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-EMPTY-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        Assert.Empty(package.ElectricalBomSnapshot);
    }

    [Fact]
    public async Task BomSave_RequiresNonStandardMaterialAndElectricalDoesNotRequireIt()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var project = await repository.CreateProjectAsync(
            new CreateProjectCommand($"STATUS-{Guid.NewGuid():N}", "BOM资料状态", "admin", @"D:\PDM\Status", @"D:\Release\Status"),
            "admin",
            default);

        var standard = Assert.Single(await workflow.ReplaceBomAsync(project.Id, BomKind.Standard,
            [new BomItemInput(1, "STD-STATUS", "标准件", 1, "件", null, null, "W1", true)],
            "admin", UserRole.Administrator, default));
        var missingMaterial = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ReplaceBomAsync(project.Id, BomKind.NonStandard,
            [new BomItemInput(1, "NONSTD-STATUS", "非标件", 1, "件", null, "M10", "W1", true)],
            "admin", UserRole.Administrator, default));
        Assert.Contains("保存前必须补全材质", missingMaterial.Message);
        Assert.Contains("第 1 行缺少材质", missingMaterial.Message);
        var nonStandard = Assert.Single(await workflow.ReplaceBomAsync(project.Id, BomKind.NonStandard,
            [new BomItemInput(1, "NONSTD-STATUS", "非标件", 1, "件", "6061", "M10", "W1", true)],
            "admin", UserRole.Administrator, default));
        var electrical = Assert.Single(await workflow.ReplaceBomAsync(project.Id, BomKind.Electrical,
            [new BomItemInput(1, "ELEC-STATUS", "电气件", 1, "件", null, null, "W1", false)],
            "admin", UserRole.Administrator, default));

        Assert.False(standard.IsComplete);
        Assert.True(nonStandard.IsComplete);
        Assert.True(electrical.IsComplete);
    }

    [Fact]
    public async Task BomImpactStage_IsSingleSelectAndCanBeCleared()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var item = Assert.Single(await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
            [new BomItemInput(1, "STD-IMPACT", "影响阶段测试", 1, "001", null, "M8", "W1", true, ImpactStage: ProjectPlanStage.Assembly)],
            "admin", UserRole.Administrator, default));

        Assert.Equal(ProjectPlanStage.Assembly, item.ImpactStage);
        var updated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(ProjectId,
            new BatchUpdateBomItemsCommand([item.Id], ["impactStage"], ImpactStage: ProjectPlanStage.Commissioning),
            "admin", UserRole.Administrator, default));
        Assert.Equal(ProjectPlanStage.Commissioning, updated.ImpactStage);

        updated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(ProjectId,
            new BatchUpdateBomItemsCommand([item.Id], ["impactStage"], ImpactStage: null),
            "admin", UserRole.Administrator, default));
        Assert.Null(updated.ImpactStage);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.BatchUpdateBomItemsAsync(ProjectId,
            new BatchUpdateBomItemsCommand([item.Id], ["impactStage"], ImpactStage: "采购"),
            "admin", UserRole.Administrator, default));
    }

    [Fact]
    public async Task BomDataStatus_UsesConfiguredRulesAndKeepsCoreFieldsRequired()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var current = await repository.GetSystemSettingsAsync(default);
        var savedSettings = await workflow.UpdateSystemSettingsAsync(current with
        {
            ValidationRules = new(
                [BomValidationFieldCatalog.DrawingNumber, BomValidationFieldCatalog.Name, BomValidationFieldCatalog.Unit, BomValidationFieldCatalog.Brand, BomValidationFieldCatalog.Quantity, BomValidationFieldCatalog.Revision],
                BomValidationFieldCatalog.NonStandardDefaults,
                BomValidationFieldCatalog.ElectricalDefaults),
            ReleaseChangeReasonTypes = ["物料问题 / 交期不满足"]
        }, "admin", UserRole.Administrator, default);
        Assert.Equal(["物料问题 / 交期不满足"], savedSettings.ReleaseChangeReasonTypes);

        var item = Assert.Single(await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
            [new BomItemInput(1, "STD-RULE", "标准件", 1, "件", null, "M10", "W1", true)],
            "admin", UserRole.Administrator, default));
        Assert.False(item.IsComplete);

        var invalid = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(current with
        {
            ValidationRules = new(
                [BomValidationFieldCatalog.Name, BomValidationFieldCatalog.Unit, BomValidationFieldCatalog.Quantity, BomValidationFieldCatalog.Revision],
                BomValidationFieldCatalog.NonStandardDefaults,
                BomValidationFieldCatalog.ElectricalDefaults)
        }, "admin", UserRole.Administrator, default));
        Assert.Contains("物料编码", invalid.Message);
    }

    [Fact]
    public async Task BomDuplicateMaterialCode_PreservesSeparateRowsAndStableIds()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);

        var created = await workflow.ReplaceBomAsync(
            ProjectId,
            BomKind.Electrical,
            [
                new BomItemInput(1, "DUP-001", "物料一", 1, "件", null, null, "W1", true),
                new BomItemInput(2, "dup-001", "物料二", 1, "件", null, null, "W1", true)
            ],
            "admin",
            UserRole.Administrator,
            default);

        Assert.Equal(2, created.Count);
        Assert.All(created, item => Assert.Equal("DUP-001", item.DrawingNumber.ToUpperInvariant()));
        Assert.Equal(2, created.Select(item => item.Id).Distinct().Count());

        var savedAgain = await workflow.ReplaceBomAsync(
            ProjectId,
            BomKind.Electrical,
            created.Select(item => new BomItemInput(
                item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material,
                item.Specification, item.Revision, item.IsComplete, Id: item.Id,
                ParentDrawingNumber: item.Sequence == 1 ? "PARENT-A" : "PARENT-B")).ToArray(),
            "admin",
            UserRole.Administrator,
            default);

        Assert.Equal(created.Select(item => item.Id), savedAgain.Select(item => item.Id));
        Assert.Equal(new[] { "PARENT-A", "PARENT-B" }, savedAgain.Select(item => item.ParentDrawingNumber));
    }

    [Fact]
    public async Task MechanicalBom_SourceItemCannotBeDeletedByFullReplacement()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var sourceItem = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "CAD-SOURCE", "图纸来源物料", 1, "件", null, "M1", "W1", true)
        {
            SourceDocumentId = Guid.NewGuid(),
            Source = "Auto"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [sourceItem], default);

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ReplaceBomAsync(
            ProjectId, BomKind.NonStandard, [], "admin", UserRole.Administrator, default));

        Assert.Contains("图纸来源物料", exception.Message);
        Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
    }

    [Fact]
    public async Task BomReplace_ZeroQuantityMovesExistingItemToRecycleBinAndPreservesItsQuantity()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var removed = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "ZERO-DELETE", "数量归零物料", 3, "件", "6061", "M3", "W1", true)
        {
            SourceDocumentId = Guid.NewGuid(),
            Source = "Auto"
        };
        var retained = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, "ZERO-KEEP", "保留物料", 2, "件", "6061", "M2", "W1", true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [removed, retained], default);

        var saved = await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItemInput(1, removed.DrawingNumber, removed.Name, 0, removed.Unit, removed.Material, removed.Specification, removed.Revision, true,
                Id: removed.Id, SourceDocumentId: removed.SourceDocumentId),
            new BomItemInput(2, retained.DrawingNumber, retained.Name, 5, retained.Unit, retained.Material, retained.Specification, retained.Revision, true,
                Id: retained.Id)
        ], "admin", UserRole.Administrator, default);

        var recycled = Assert.Single(saved, item => item.Id == removed.Id);
        Assert.True(recycled.IsManuallyExcluded);
        Assert.Equal(3, recycled.Quantity);
        Assert.Equal("admin", recycled.DeletedBy);
        Assert.Equal("数量修改为0，系统自动删除", recycled.DeleteReason);
        Assert.Equal(5, Assert.Single(saved, item => item.Id == retained.Id).Quantity);
        Assert.Contains(await repository.ListAuditAsync("admin", UserRole.Administrator, 100, default),
            entry => entry.Action == "bom.replace" && entry.Detail.Contains("零数量移入回收站:1", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BomReplace_RejectsZeroQuantityForANewItem()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.ReplaceBomAsync(
            ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "ZERO-NEW", "新增零数量物料", 0, "件", null, "M1", "W1", true)],
            "admin", UserRole.Administrator, default));

        Assert.Contains("新增BOM物料的数量必须大于0", exception.Message);
    }

    [Fact]
    public async Task BomRecycleBin_PreservesManualAndSourceItemsAndRestoresManualSnapshot()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var manual = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 1, "MANUAL-DELETE", "人工物料", 1, "件", null, null, "W1", true);
        var keep = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 2, "MANUAL-KEEP", "保留物料", 1, "件", null, null, "W1", true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Electrical, [manual, keep], default);

        var remaining = await workflow.BatchDeleteBomItemsAsync(ProjectId, new([manual.Id], "误删测试"), "admin", UserRole.Administrator, default);

        var deletedManual = Assert.Single(remaining, item => item.Id == manual.Id);
        Assert.True(deletedManual.IsManuallyExcluded);
        Assert.NotNull(deletedManual.DeletedAt);
        Assert.Equal("admin", deletedManual.DeletedBy);
        Assert.Equal("误删测试", deletedManual.DeleteReason);
        Assert.Contains(remaining, item => item.Id == keep.Id);

        var restoredManual = await workflow.BatchRestoreBomItemsAsync(ProjectId, new([manual.Id]), "admin", UserRole.Administrator, default);
        var restored = Assert.Single(restoredManual, item => item.Id == manual.Id);
        Assert.False(restored.IsManuallyExcluded);
        Assert.Null(restored.DeletedAt);
        Assert.Equal(manual.DrawingNumber, restored.DrawingNumber);
        Assert.Equal(manual.Name, restored.Name);

        var source = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "CAD-KEEP", "图纸来源物料", 1, "件", null, null, "W1", true)
        {
            SourceDocumentId = Guid.NewGuid(),
            Source = "Auto"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [source], default);

        var afterSourceDelete = await workflow.BatchDeleteBomItemsAsync(
            ProjectId, new([source.Id], "从当前BOM移除"), "admin", UserRole.Administrator, default);
        var excluded = Assert.Single(afterSourceDelete, item => item.Id == source.Id);
        Assert.True(excluded.IsManuallyExcluded);
        Assert.Equal("ManuallyExcluded", excluded.ReconciliationStatus);
        Assert.Equal("从当前BOM移除", excluded.DeleteReason);

        await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var afterRegeneration = Assert.Single(
            await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default), item => item.Id == source.Id);
        Assert.True(afterRegeneration.IsManuallyExcluded);

        var pendingRemoval = afterRegeneration with
        {
            Id = Guid.NewGuid(),
            DrawingNumber = "CAD-MISSING",
            SourceDocumentId = Guid.NewGuid(),
            IsManuallyExcluded = false,
            IsPendingRemoval = true,
            ReconciliationStatus = "PendingRemoval",
            ReconciliationNote = "最新图档源数据中已不存在，等待确认删除或人工保留。"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [afterRegeneration, pendingRemoval], default);
        var afterConfirmedRemoval = await workflow.BatchDeleteBomItemsAsync(
            ProjectId, new([pendingRemoval.Id], "确认源数据已移除"), "admin", UserRole.Administrator, default);
        Assert.True(Assert.Single(afterConfirmedRemoval, item => item.Id == pendingRemoval.Id).IsManuallyExcluded);
        Assert.Contains(await repository.ListAuditAsync("admin", UserRole.Administrator, 100, default),
            entry => entry.Action == "bom.batch-delete" && entry.Detail.Contains("CAD-MISSING", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BomRecycleBin_PermanentlyDeletesOnlyRecycledManualItemsAndAuditsTheAction()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var manual = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 1, "MANUAL-DELETE", "人工删除项", 1, "件", null, null, "W1", true)
        {
            Source = "Manual",
            IsManuallyExcluded = true,
            DeletedBy = "admin",
            DeleteReason = "测试"
        };
        var source = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 2, "SOURCE-KEEP", "有源保留项", 1, "件", null, null, "W1", true)
        {
            Source = "Auto",
            SourceDocumentId = Guid.NewGuid(),
            IsManuallyExcluded = true
        };
        var activeManual = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 3, "MANUAL-ACTIVE", "未删除项", 1, "件", null, null, "W1", true)
        {
            Source = "Manual"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Electrical, [manual, source, activeManual], default);

        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.PermanentlyDeleteManualBomItemsAsync(
            ProjectId, new([source.Id]), "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.PermanentlyDeleteManualBomItemsAsync(
            ProjectId, new([activeManual.Id]), "admin", UserRole.Administrator, default));

        var remaining = await workflow.PermanentlyDeleteManualBomItemsAsync(
            ProjectId, new([manual.Id]), "admin", UserRole.Administrator, default);

        Assert.DoesNotContain(remaining, item => item.Id == manual.Id);
        Assert.Contains(remaining, item => item.Id == source.Id);
        Assert.Contains(remaining, item => item.Id == activeManual.Id);
        Assert.Contains(await repository.ListAuditAsync("admin", UserRole.Administrator, 100, default),
            entry => entry.Action == "bom.permanent-delete-manual" && entry.Detail.Contains("MANUAL-DELETE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BomRecycleBin_AllowsEmptyReasonAndDuplicateMaterialCodeRestore()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var active = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 1, "DUPLICATE", "当前物料", 1, "001", null, null, "W1", true);
        var recycled = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 2, "DUPLICATE", "回收站物料", 1, "001", null, null, "W1", true)
        {
            IsManuallyExcluded = true,
            DeletedAt = DateTimeOffset.UtcNow,
            DeletedBy = "admin",
            DeleteReason = "测试"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Electrical, [active, recycled], default);

        var afterDelete = await workflow.BatchDeleteBomItemsAsync(
            ProjectId, new([active.Id], " "), "admin", UserRole.Administrator, default);
        var deleted = Assert.Single(afterDelete, item => item.Id == active.Id);
        Assert.True(deleted.IsManuallyExcluded);
        Assert.Equal("未填写删除原因", deleted.DeleteReason);
        var restored = await workflow.BatchRestoreBomItemsAsync(
            ProjectId, new([recycled.Id]), "admin", UserRole.Administrator, default);

        var unchanged = await repository.GetBomAsync(ProjectId, BomKind.Electrical, default);
        Assert.True(Assert.Single(unchanged, item => item.Id == active.Id).IsManuallyExcluded);
        Assert.False(Assert.Single(restored, item => item.Id == recycled.Id).IsManuallyExcluded);
        Assert.False(Assert.Single(unchanged, item => item.Id == recycled.Id).IsManuallyExcluded);
    }

    [Fact]
    public async Task BomReplace_DoesNotMistakeAnActiveSourceRowForARecycledRowAndNamesTheRealConflict()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var sourceDocumentId = Guid.NewGuid();
        var active = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "ACTIVE-001", "当前在用物料", 1, "001", "6061", "M1", "W1", true)
        {
            Source = "Auto",
            SourceDocumentId = sourceDocumentId,
            SourceConfiguration = "默认",
            SourceInstancePath = "ROOT/ACTIVE"
        };
        var recycled = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, string.Empty, "旧回收物料", 1, "001", "6061", "M1", "W1", true)
        {
            Source = "Auto",
            SourceDocumentId = sourceDocumentId,
            SourceConfiguration = "默认",
            IsManuallyExcluded = true,
            DeletedAt = DateTimeOffset.UtcNow,
            DeletedBy = "admin",
            DeleteReason = "旧装配实例"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [active, recycled], default);

        var saved = await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItemInput(1, active.DrawingNumber, active.Name, active.Quantity, active.Unit, active.Material, active.Specification, active.Revision, true,
                Id: active.Id, SourceDocumentId: active.SourceDocumentId, SourceConfiguration: active.SourceConfiguration, SourceInstancePath: active.SourceInstancePath)
        ], "admin", UserRole.Administrator, default);

        Assert.Contains(saved, item => item.Id == active.Id && !item.IsManuallyExcluded);
        var conflict = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItemInput(1, recycled.DrawingNumber, recycled.Name, recycled.Quantity, recycled.Unit, recycled.Material, recycled.Specification, recycled.Revision, true,
                Id: recycled.Id, SourceDocumentId: recycled.SourceDocumentId, SourceConfiguration: recycled.SourceConfiguration)
        ], "admin", UserRole.Administrator, default));
        Assert.Contains("旧回收物料", conflict.Message);
        Assert.DoesNotContain("物料“”", conflict.Message);
    }

    [Fact]
    public async Task OrganizationHierarchy_RejectsMoreThanTenLevels()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var organizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        Guid? parentUnitId = null;

        for (var level = 1; level <= 10; level++)
        {
            var unit = await workflow.SaveOrganizationUnitAsync(
                new SaveOrganizationUnitCommand(null, organizationId, parentUnitId, $"L{level}", $"第{level}级组织",
                    level == 1 ? OrganizationUnitKind.BusinessDivision : OrganizationUnitKind.Department, true, level),
                "admin", UserRole.Administrator, default);
            parentUnitId = unit.Id;
        }

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, parentUnitId, "L11", "第11级组织", OrganizationUnitKind.Team, true, 11),
            "admin", UserRole.Administrator, default));

        Assert.Equal("公司下的组织层级不能超过10级。", exception.Message);
    }

    [Fact]
    public async Task OrganizationCode_UsesParentPathAndOnlyFinalCodeMustBeUnique()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var organizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var t1 = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "T1", "T1事业部", OrganizationUnitKind.BusinessDivision, true, 0),
            "admin", UserRole.Administrator, default);
        var t2 = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "T2", "T2事业部", OrganizationUnitKind.BusinessDivision, true, 1),
            "admin", UserRole.Administrator, default);
        var t3 = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "T3", "T3事业部", OrganizationUnitKind.BusinessDivision, true, 2),
            "admin", UserRole.Administrator, default);

        var t1Mechanical = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, t1.Id, "JX", "T1机械组", OrganizationUnitKind.Department, true, 0),
            "admin", UserRole.Administrator, default);
        var t2Mechanical = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, t2.Id, "T2-JX", "T2机械组", OrganizationUnitKind.Department, true, 0),
            "admin", UserRole.Administrator, default);

        Assert.Equal("T1-JX", t1Mechanical.Code);
        Assert.Equal("T2-JX", t2Mechanical.Code);
        var edited = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(t1Mechanical.Id, organizationId, t1.Id, "T1-JX", "T1机械组", OrganizationUnitKind.Department, true, 0),
            "admin", UserRole.Administrator, default);
        Assert.Equal("T1-JX", edited.Code);
        var conflict = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, t1.Id, "JX", "重复机械组", OrganizationUnitKind.Department, true, 1),
            "admin", UserRole.Administrator, default));
        Assert.Equal("同一公司内的完整组织编码已经存在。", conflict.Message);
        var moved = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(t1Mechanical.Id, organizationId, t3.Id, "T1-JX", "T3机械组", OrganizationUnitKind.Department, true, 0),
            "admin", UserRole.Administrator, default);
        Assert.Equal("T3-JX", moved.Code);
    }

    [Fact]
    public async Task ProjectExecutionUnit_RequiresManufacturingDepartment()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var organizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var ordinaryDepartment = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "ORDINARY", "普通部门", OrganizationUnitKind.BusinessDivision, true, 0, false),
            "admin", UserRole.Administrator, default);

        var assignmentException = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SetProjectExecutionUnitAsync(
            ProjectId, ordinaryDepartment.Id, "admin", UserRole.Administrator, default));
        Assert.Equal("承接部门不存在、未启用或未设为制造部门。", assignmentException.Message);

        var manufacturingDepartment = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "MANUFACTURING", "T2事业部", OrganizationUnitKind.BusinessDivision, true, 0, true),
            "admin", UserRole.Administrator, default);
        Assert.True(manufacturingDepartment.CanManufacture);

        var nestedException = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, manufacturingDepartment.Id, "NESTED", "下级制造部门", OrganizationUnitKind.Department, true, 0, true),
            "admin", UserRole.Administrator, default));
        Assert.Equal("只有公司直属部门可以设为制造部门。", nestedException.Message);
    }

    [Fact]
    public async Task OrganizationManagers_CanBeAssignedToChildUnitAndBecomeMembers()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        var organizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var division = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "MANAGER-DIV", "负责人测试事业部", OrganizationUnitKind.BusinessDivision, true, 0),
            "admin", UserRole.Administrator, default);
        var department = await workflow.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, division.Id, "MANAGER-DEPT", "负责人测试子部门", OrganizationUnitKind.Department, true, 0),
            "admin", UserRole.Administrator, default);

        var directory = await workflow.SetOrganizationUnitManagersAsync(
            department.Id, "admin", [], "admin", UserRole.Administrator, default);

        Assert.Equal("admin", Assert.Single(directory.Managers, item => item.UnitId == department.Id).PrimaryManager);
        var membership = Assert.Single(directory.Memberships, item => item.UnitId == department.Id && item.Username == "admin");
        Assert.True(membership.IsPrimary);
    }

    [Fact]
    public async Task MechanicalBomPreview_KeepsUnclassifiedAndManualUnmatchedItemsWithoutMutatingStoredBom()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var storedBefore = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ToArray();

        var preview = await workflow.GenerateMechanicalBomAsync(ProjectId, false, "admin", UserRole.Administrator, default);

        Assert.False(preview.Applied);
        Assert.True(preview.UnclassifiedCount > 0);
        Assert.Contains(preview.UnclassifiedItems, item => item.IsPendingClassification && item.Kind == BomKind.Unclassified);
        Assert.DoesNotContain(preview.NonStandardItems, item => item.IsPendingClassification);
        Assert.True(preview.ManualUnmatchedCount > 0);
        var storedAfterPreview = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        Assert.Equal(storedBefore.Length, storedAfterPreview.Count);
        Assert.DoesNotContain(storedAfterPreview, item => item.IsPendingClassification || item.IsManualUnmatched);

        var applied = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        Assert.True(applied.Applied);
        Assert.Equal(1, repository.BomBatchApplyCount);
        var appliedItems = applied.StandardItems.Concat(applied.NonStandardItems).Concat(applied.UnclassifiedItems).Concat(applied.ElectricalItems).ToArray();
        Assert.Equal(appliedItems.Length, appliedItems.Select(item => item.Id).Distinct().Count());
        Assert.Contains(await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default), item => item.IsPendingClassification);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default), item => item.IsPendingClassification);
    }

    [Fact]
    public async Task SavingSameCodeManualBomItem_AutomaticallyFlagsConflictAndMergesToLatestSource()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await BusinessTestRepository.ArchiveSeedComponentRootAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var sourceDocument = await repository.FindDocumentAsync(Guid.Parse("22222222-2222-2222-2222-222222222223"), default)
            ?? throw new InvalidOperationException();
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var sourceProperties = StandardMaterialProperties("DUP-MATERIAL-01", "M20", "测试品牌");
        sourceProperties[CadPropertyCardSnapshot.ScopePrefix + "物料名称"] = "Global";
        sourceProperties["全局/物料名称"] = "同编码源物料";
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/duplicate-source.sldprt", 10, new string('D', 64), DateTimeOffset.UtcNow),
            "重复编码对账测试", sourceProperties, snapshot, [], [], ForceVersion: true), default);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var source = generated.StandardItems.Concat(generated.NonStandardItems)
            .Where(item => item.SourceDocumentId.HasValue && !item.IsPendingClassification && !string.IsNullOrWhiteSpace(item.DrawingNumber))
            .GroupBy(item => item.DrawingNumber, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(group => group.Count())
            .First()
            .First();
        var existing = await repository.GetBomAsync(ProjectId, source.Kind, default);
        var inputs = existing.Select(item => new BomItemInput(
            item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material, item.Specification, item.Revision, item.IsComplete,
            SourceDocumentId: item.SourceDocumentId, SourceConfiguration: item.SourceConfiguration, Remark: item.Remark, Brand: item.Brand,
            SurfaceTreatment: item.SurfaceTreatment, Weight: item.Weight, IsPendingClassification: item.IsPendingClassification,
            IsManualUnmatched: item.IsManualUnmatched, IsManuallyRetained: item.IsManuallyRetained, Id: item.Id,
            SourceInstancePath: item.SourceInstancePath, ParentDrawingNumber: item.ParentDrawingNumber, HeatTreatment: item.HeatTreatment,
            EngineeringKitReferenceId: item.EngineeringKitReferenceId, EngineeringKitId: item.EngineeringKitId,
            EngineeringKitRevisionId: item.EngineeringKitRevisionId, EngineeringKitCode: item.EngineeringKitCode,
            EngineeringKitVersionNumber: item.EngineeringKitVersionNumber, EngineeringKitComponentId: item.EngineeringKitComponentId,
            EngineeringKitComponentOptional: item.EngineeringKitComponentOptional, IsWearPart: item.IsWearPart, ImpactStage: item.ImpactStage))
            .Append(new BomItemInput(
                existing.Count + 1, source.DrawingNumber, "人工维护名称", 999, source.Unit, source.Material ?? "Q235B",
                source.Specification ?? "人工型号", source.Revision, true, Remark: "人工备注保留", IsWearPart: true,
                ImpactStage: ProjectPlanStage.Assembly))
            .ToArray();

        var saved = await workflow.ReplaceBomAsync(ProjectId, source.Kind, inputs, "admin", UserRole.Administrator, default);
        var duplicate = Assert.Single(saved, item => item.Source == "Manual" && item.DrawingNumber == source.DrawingNumber);
        Assert.Equal("DuplicateSourcePending", duplicate.ReconciliationStatus);
        Assert.True(duplicate.IsManualUnmatched);
        Assert.Contains(saved, item => item.SourceDocumentId == source.SourceDocumentId && item.IsManuallyExcluded
            && item.ReconciliationStatus == "DuplicateSourcePending");

        var resolved = await workflow.ResolveBomItemAsync(ProjectId, duplicate.Id,
            new ResolveBomItemCommand("merge-source"), "admin", UserRole.Administrator, default);
        var activeSources = resolved.Where(item => item.SourceDocumentId.HasValue && !item.IsManuallyExcluded
            && string.Equals(item.DrawingNumber, source.DrawingNumber, StringComparison.OrdinalIgnoreCase)).ToArray();
        var expectedSourceQuantity = generated.StandardItems.Concat(generated.NonStandardItems)
            .Where(item => item.SourceDocumentId.HasValue && string.Equals(item.DrawingNumber, source.DrawingNumber, StringComparison.OrdinalIgnoreCase))
            .Sum(item => item.Quantity);

        Assert.NotEmpty(activeSources);
        Assert.Equal(expectedSourceQuantity, activeSources.Sum(item => item.Quantity));
        Assert.All(activeSources, item =>
        {
            Assert.Equal("人工备注保留", item.Remark);
            Assert.Equal(ProjectPlanStage.Assembly, item.ImpactStage);
            Assert.True(item.IsWearPart);
        });
        Assert.Contains(resolved, item => item.Id == duplicate.Id && item.IsManuallyExcluded
            && item.ReconciliationStatus == "DuplicateSourceMerged");
    }

    [Fact]
    public async Task MechanicalBomSource_PreservesEmptyCardFieldsWithoutLegacyNamesOrConfigurationFallback()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await BusinessTestRepository.ArchiveSeedComponentRootAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var sourceDocument = await repository.FindDocumentAsync(
            Guid.Parse("22222222-2222-2222-2222-222222222223"), default) ?? throw new InvalidOperationException();
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/part-name.sldasm", 10, new string('A', 64), DateTimeOffset.UtcNow),
            "零件名称映射测试",
            new Dictionary<string, string?>
            {
                [CadPropertyCardSnapshot.SchemaKey] = "1",
                [CadPropertyCardSnapshot.ScopePrefix + "物料分类"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "物料编码"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "物料名称"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "材质"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "备注"] = "Global",
                ["全局/物料分类"] = "标准件",
                ["全局/物料编码"] = "",
                ["全局/物料名称"] = "",
                ["全局/材质"] = "",
                ["配置:Default/材质"] = "旧材料",
                ["全局/备注"] = "卡内备注",
                ["全局/数量"] = "0",
                ["全局/零件名称"] = "真空箱泵组安装架"
            },
            snapshot,
            [],
            [],
            ForceVersion: true,
            Name: "R70000050.02-1/CQ-WS-ISO63-PT2-20250520113101861-1"), default);

        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, false, "admin", UserRole.Administrator, default);
        var sourceItem = Assert.Single(generated.StandardItems, item => item.SourceDocumentId == sourceDocument.Id);

        Assert.Equal("", sourceItem.Name);
        Assert.Equal("", sourceItem.DrawingNumber);
        Assert.Null(sourceItem.Material);
        Assert.Equal("卡内备注", sourceItem.Remark);
        Assert.True(sourceItem.Quantity > 0);
        Assert.False(sourceItem.IsComplete);
    }

    [Fact]
    public async Task MechanicalBomReconcile_PreservesManuallyClassifiedDrawingItems()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification);

        await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], BomKind.NonStandard),
            "admin", UserRole.Administrator, default);

        var reconciled = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var classified = Assert.Single(reconciled.NonStandardItems, item => item.Id == pending.Id);
        Assert.False(classified.IsPendingClassification);
        Assert.True(classified.IsManuallyOverridden);
        Assert.Equal("ManualOverrideMismatch", classified.ReconciliationStatus);
        Assert.Contains("物料分类", classified.ReconciliationNote);
        Assert.Equal(generated.UnclassifiedCount - 1, reconciled.UnclassifiedCount);
    }

    [Theory]
    [InlineData(BomKind.Virtual)]
    [InlineData(BomKind.ComponentDrawing)]
    public async Task MechanicalBom_SourceOnlyClassificationRemainsOnlyInSourceData(BomKind kind)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await BusinessTestRepository.ArchiveSeedComponentRootAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);

        var snapshot = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        await repository.CheckoutAsync(pending.SourceDocumentId!.Value, "admin", default);
        await repository.CheckInVersionAsync(pending.SourceDocumentId.Value, "admin", new DocumentVersionCommit(
            new StoredFile("versions/source-only.sldasm", 10, new string('B', 64), DateTimeOffset.UtcNow),
            "存档源数据", new Dictionary<string, string?>(), snapshot, [], [], ForceVersion: true), default);

        var updated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], kind),
            "admin", UserRole.Administrator, default));
        var sourceData = await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default);

        Assert.Equal(kind, updated.Kind);
        if (kind == BomKind.ComponentDrawing)
        {
            var writeback = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
            Assert.Equal("部件图", writeback.Properties["物料分类"]);
            Assert.Equal(CadPropertyWritebackStatus.Pending, updated.PropertyWritebackStatus);
        }
        Assert.Contains(await repository.GetBomAsync(ProjectId, kind, default), item => item.Id == pending.Id);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.Standard, default), item => item.Id == pending.Id);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default), item => item.Id == pending.Id);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default), item => item.Id == pending.Id);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.Electrical, default), item => item.Id == pending.Id);
        Assert.Contains(sourceData, item => item.Id == pending.Id && item.Kind == kind && !item.IsPendingClassification);
        var reconciled = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        Assert.Contains(kind == BomKind.Virtual ? reconciled.VirtualItems : reconciled.ComponentDrawingItems, item => item.Id == pending.Id);
        Assert.DoesNotContain(reconciled.UnclassifiedItems, item => item.Id == pending.Id);
        await workflow.ReclassifyBomItemsFromSourceAsync(ProjectId,
            new ReclassifyBomItemsFromSourceCommand([pending.Id], BomKind.NonStandard), "admin", UserRole.Administrator, default);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, kind, default), item => item.Id == pending.Id);
        Assert.Contains(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default), item => item.Id == pending.Id);
    }

    [Fact]
    public async Task MechanicalBom_ComponentDrawingMigratesPendingItemAndPreservesChildHierarchy()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await BusinessTestRepository.ArchiveSeedComponentRootAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var before = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var assemblyId = Guid.Parse("22222222-2222-2222-2222-222222222223");
        var pending = Assert.Single(before.UnclassifiedItems, item => item.SourceDocumentId == assemblyId);
        var snapshot = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        await repository.CheckoutAsync(assemblyId, "admin", default);
        await repository.CheckInVersionAsync(assemblyId, "admin", new DocumentVersionCommit(
            new StoredFile("versions/component.sldasm", 10, new string('C', 64), DateTimeOffset.UtcNow),
            "部件图分类", new Dictionary<string, string?>
            {
                [CadPropertyCardSnapshot.ScopePrefix + "物料分类"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "物料编码"] = "Global",
                ["全局/物料分类"] = "部件图",
                ["全局/物料编码"] = "COMPONENT-001"
            }, snapshot, [], [], ForceVersion: true), default);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var component = Assert.Single(generated.ComponentDrawingItems, item => item.SourceDocumentId == assemblyId);
        Assert.Equal(pending.Id, component.Id);
        Assert.False(component.IsPendingClassification);
        Assert.DoesNotContain(generated.UnclassifiedItems, item => item.SourceDocumentId == assemblyId);
        Assert.Contains(generated.UnclassifiedItems, item => item.SourceDocumentId == Guid.Parse("22222222-2222-2222-2222-222222222224"));
        Assert.DoesNotContain(generated.StandardItems.Concat(generated.NonStandardItems).Concat(generated.ElectricalItems), item => item.Id == component.Id);
        var source = await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.Contains(source, item => item.Id == component.Id && item.Kind == BomKind.ComponentDrawing && !item.IsPendingClassification);
        var child = Assert.Single(source, item => item.SourceDocumentId == Guid.Parse("22222222-2222-2222-2222-222222222224"));
        Assert.Equal("COMPONENT-001", child.ParentDrawingNumber);
        Assert.Equal(2, child.Quantity);
        Assert.Equal(pending.SourceInstancePath, component.SourceInstancePath);
    }

    [Fact]
    public async Task DrawingSource_AllowsOnlyFourMechanicalCategories()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], BomKind.Electrical),
            "admin", UserRole.Administrator, default));

        Assert.Contains("只能归入标准件或非标件BOM", exception.Message);
        Assert.Contains("虚拟件和部件图", exception.Message);
        Assert.Contains(await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default), item => item.Id == pending.Id);
        Assert.DoesNotContain(await repository.GetBomAsync(ProjectId, BomKind.Electrical, default), item => item.Id == pending.Id);
    }

    [Fact]
    public async Task MechanicalReconcile_PreservesIndependentElectricalBomAndRawSourceExcludesIt()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var electrical = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Electrical, 1, "EL-INDEPENDENT", "独立电气件", 1, "件", null, "E1", "W1", true)
        {
            Source = "Manual"
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Electrical, [electrical], default);

        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var sourceData = await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default);

        Assert.Contains(generated.ElectricalItems, item => item.Id == electrical.Id);
        Assert.Contains(await repository.GetBomAsync(ProjectId, BomKind.Electrical, default), item => item.Id == electrical.Id);
        Assert.DoesNotContain(sourceData, item => item.Kind == BomKind.Electrical || item.Id == electrical.Id);
    }

    [Fact]
    public async Task BomSourceView_ReportsQuantityDifferenceAgainstReferenceTree()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);
        var sourceItem = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], BomKind.NonStandard),
            "admin", UserRole.Administrator, default));

        var inflated = sourceItem with { Quantity = sourceItem.Quantity + 1 };
        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.NonStandard,
            (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default))
                .Select(item => item.Id == inflated.Id ? inflated : item)
                .ToArray(),
            default);

        var sourceView = await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default);
        var reported = Assert.Single(sourceView, item => item.Id == inflated.Id);
        Assert.Equal("ManualOverrideMismatch", reported.ReconciliationStatus);
        Assert.Contains("数量", reported.ReconciliationNote);

        var restored = Assert.Single(await workflow.RestoreBomItemsFromSourceAsync(
            ProjectId, new RestoreBomItemsFromSourceCommand([inflated.Id]), "admin", UserRole.Administrator, default));
        Assert.Equal(sourceItem.Quantity, restored.Quantity);
        Assert.Equal("SourceMatched", restored.ReconciliationStatus);
        Assert.DoesNotContain("数量", restored.ReconciliationNote);
    }

    [Fact]
    public async Task NonStandardReconciliation_IgnoresNameAndReportsMaterialDifference()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);
        var sourceItem = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], BomKind.NonStandard),
            "admin", UserRole.Administrator, default));
        var maintainedName = sourceItem.Name + "-维护值";

        var updated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([sourceItem.Id], ["name"], Name: maintainedName),
            "admin", UserRole.Administrator, default));
        var raw = Assert.Single(await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default),
            item => item.SourceDocumentId == sourceItem.SourceDocumentId && item.SourceConfiguration == sourceItem.SourceConfiguration);

        Assert.Equal(maintainedName, updated.Name);
        Assert.NotEqual(maintainedName, raw.Name);
        Assert.Equal("SourceMatched", updated.ReconciliationStatus);
        Assert.DoesNotContain("物料分类", updated.ReconciliationNote);
        Assert.DoesNotContain("物料名称", updated.ReconciliationNote);

        var materialUpdated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([sourceItem.Id], ["material"], Material: "6061"),
            "admin", UserRole.Administrator, default));

        Assert.Equal("SourceMatched", materialUpdated.ReconciliationStatus);
        Assert.DoesNotContain("材质", materialUpdated.ReconciliationNote);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MechanicalBom_BlankCadCodePreservesAssignedNonStandardCode(bool recoverReleasedCode)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var initial = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = initial.UnclassifiedItems.First(item => item.SourceDocumentId.HasValue);
        var documentId = pending.SourceDocumentId!.Value;
        if (!string.IsNullOrWhiteSpace((await repository.FindDocumentAsync(documentId, default))!.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(documentId, "admin", "测试准备", default);
        await repository.CheckoutAsync(documentId, "admin", default);
        var snapshot = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        await repository.CheckInVersionAsync(documentId, "admin", new DocumentVersionCommit(
            new StoredFile("versions/blank-code.sldprt", 10, new string('B', 64), DateTimeOffset.UtcNow),
            "空编码测试", new Dictionary<string, string?>
            {
                [CadPropertyCardSnapshot.ScopePrefix + "物料分类"] = "Global",
                [CadPropertyCardSnapshot.ScopePrefix + "物料编码"] = "Global",
                ["全局/物料分类"] = "非标件", ["全局/物料编码"] = ""
            }, snapshot, [], [], ForceVersion: true), default);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var sourceItem = generated.NonStandardItems.First(item => item.SourceDocumentId == documentId);
        var assigned = sourceItem with { DrawingNumber = "02041000012", IsManuallyOverridden = false };
        var coded = generated.NonStandardItems.Select(item => item.Id == assigned.Id ? assigned : item).ToArray();
        var draft = await repository.SaveBomDraftAsync(ProjectId, BomKind.NonStandard, coded, "admin", default);
        await repository.SetBomVersionStateAsync([draft.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
            recoverReleasedCode ? generated.NonStandardItems : coded, default);

        var result = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        Assert.Equal("02041000012", Assert.Single(result.NonStandardItems, item => item.Id == assigned.Id).DrawingNumber);
        var raw = await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.Equal("", Assert.Single(raw, item => item.Id == assigned.Id).DrawingNumber);
    }

    [Fact]
    public async Task BomReleaseConfirmation_ExcludesOnlyConfirmedWorkFromRelease()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var selected = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).First();
        var ignored = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, "02041999999", "本次无需发布件", 1, "001", "钢", "TEST", "A", true);
        var baseline = await repository.SaveBomDraftAsync(ProjectId, BomKind.NonStandard, [ignored], "admin", default);
        await repository.SetBomVersionStateAsync([baseline.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [selected, ignored with { Revision = "A-W1" }], default);
        var current = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).Single(item => item.Id == ignored.Id);
        await workflow.ConfirmBomReleaseNotRequiredAsync(ProjectId, new Dictionary<Guid, string> { [ignored.Id] = current.ReleaseReviewToken! }, true, "人工确认", "admin", UserRole.Administrator, default);
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        Assert.Equal(selected.Id, Assert.Single(package.NonStandardBomSnapshot).Id);
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).Count);
        Assert.Equal("A", Assert.Single((await repository.FindBomVersionAsync(ProjectId, baseline.Id, default))!.Items).Revision);
    }

    [Theory]
    [InlineData("refresh")]
    [InlineData("revoke")]
    [InlineData("bom-change")]
    [InlineData("impact-change")]
    [InlineData("model-change")]
    [InlineData("drawing-change")]
    public async Task BomReleaseConfirmation_IsLimitedToConfirmedContent(string scenario)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var relation = (await repository.ListDocumentRelationsAsync(ProjectId, default)).First();
        var item = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "02041009999", "测试零件", 1, "001", "钢", "TEST", "W1", true)
        { SourceDocumentId = relation.ModelDocumentId, Source = "Auto" };
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [item], default);
        var baseline = await repository.SaveBomDraftAsync(ProjectId, BomKind.NonStandard, [item], "admin", default);
        await repository.SetBomVersionStateAsync([baseline.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [item with { Revision = "A-W1" }], default);
        var before = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var tokens = new Dictionary<Guid, string> { [item.Id] = before.ReleaseReviewToken! };
        await workflow.ConfirmBomReleaseNotRequiredAsync(ProjectId, tokens, true, null, "admin", UserRole.Administrator, default);
        Assert.NotNull(Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ReleaseConfirmation);
        if (scenario == "revoke")
            await workflow.ConfirmBomReleaseNotRequiredAsync(ProjectId, tokens, false, null, "admin", UserRole.Administrator, default);
        if (scenario == "bom-change")
            await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [item with { Revision = "A-W1", Material = "铝" }], default);
        if (scenario == "impact-change")
            await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [item with { Revision = "A-W1", ImpactStage = ProjectPlanStage.Assembly }], default);
        if (scenario is "model-change" or "drawing-change")
        {
            var id = scenario == "model-change" ? relation.ModelDocumentId : relation.DrawingDocumentId;
            if (!string.IsNullOrWhiteSpace((await repository.FindDocumentAsync(id, default))!.CheckedOutBy))
                await repository.ForceReleaseCheckoutAsync(id, "admin", "测试准备", default);
            await repository.CheckoutAsync(id, "admin", default);
            var snapshot = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
            await repository.CheckInVersionAsync(id, "admin", new DocumentVersionCommit(
                new StoredFile("versions/confirmation-test.sldprt", 123, new string('F', 64), DateTimeOffset.UtcNow),
                "确认后新修改", new Dictionary<string, string?> { ["测试"] = scenario }, snapshot, [], [], ForceVersion: true), default);
        }
        var after = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        Assert.Equal(scenario == "refresh", after.ReleaseConfirmation is not null);
        if (scenario is "bom-change" or "impact-change" or "model-change" or "drawing-change")
            await Assert.ThrowsAsync<PdmConflictException>(() => workflow.ConfirmBomReleaseNotRequiredAsync(ProjectId, tokens, true, "旧页面", "admin", UserRole.Administrator, default));
        Assert.Equal("W1", Assert.Single((await repository.FindBomVersionAsync(ProjectId, baseline.Id, default))!.Items).Revision);
    }

    [Fact]
    public async Task ApplyingMaterialCode_IgnoresSourceCodeAndBlankSourceModelAndBrand()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var initial = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = initial.UnclassifiedItems.First(item => item.SourceDocumentId.HasValue);
        var sourceDocument = await repository.FindDocumentAsync(pending.SourceDocumentId!.Value, default) ?? throw new InvalidOperationException();
        if (!string.IsNullOrWhiteSpace(sourceDocument.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(sourceDocument.Id, "admin", "测试准备", default);
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        var properties = new Dictionary<string, string?>
        {
            [CadPropertyCardSnapshot.ScopePrefix + "物料分类"] = "Global",
            [CadPropertyCardSnapshot.ScopePrefix + "物料编码"] = "Global",
            ["全局/物料分类"] = "标准件",
            ["全局/物料编码"] = "01020014733"
        };
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/material-code.sldprt", 10, new string('B', 64), DateTimeOffset.UtcNow),
            "料号对账测试", properties, snapshot, [], [], ForceVersion: true), default);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var sourceItem = generated.StandardItems.First(item => item.SourceDocumentId == sourceDocument.Id);
        var stale = sourceItem with
        {
            Specification = sourceItem.Specification + "-人工修改",
            ReconciliationStatus = "ManualOverrideMismatch",
            ReconciliationNote = "BOM维护值与最新图档源数据不一致：物料编码。"
        };
        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.Standard,
            generated.StandardItems.Select(item => item.Id == stale.Id ? stale : item).ToArray(),
            default);

        var updated = await workflow.ApplyMaterialCodeToBomAsync(
            ProjectId, stale.Id, "01020014734", "admin", default);

        Assert.Equal("SourceMatched", updated.ReconciliationStatus);
        Assert.DoesNotContain("物料编码", updated.ReconciliationNote);
        Assert.DoesNotContain("型号", updated.ReconciliationNote);
        Assert.DoesNotContain("品牌", updated.ReconciliationNote);
    }

    [Fact]
    public async Task ApplyingMaterialCode_ReportsOnlyNonBlankSourceModelAndBrandDifferences()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var initial = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = initial.UnclassifiedItems.First(item => item.SourceDocumentId.HasValue);
        var sourceDocument = await repository.FindDocumentAsync(pending.SourceDocumentId!.Value, default) ?? throw new InvalidOperationException();
        if (!string.IsNullOrWhiteSpace(sourceDocument.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(sourceDocument.Id, "admin", "测试准备", default);
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/source-model-brand.sldprt", 10, new string('E', 64), DateTimeOffset.UtcNow),
            "源数据型号品牌对账测试", StandardMaterialProperties("SOURCE-CODE", "SHF20", "美亚特"), snapshot, [], [], ForceVersion: true), default);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var sourceItem = generated.StandardItems.First(item => item.SourceDocumentId == sourceDocument.Id);
        var maintained = sourceItem with
        {
            DrawingNumber = "BOM-CODE",
            Specification = "OTHER-MODEL",
            Brand = "其他品牌"
        };
        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.Standard,
            generated.StandardItems.Select(item => item.Id == maintained.Id ? maintained : item).ToArray(),
            default);

        var updated = await workflow.ApplyMaterialCodeToBomAsync(
            ProjectId, maintained.Id, "BOM-CODE", "admin", default);

        Assert.Equal("ManualOverrideMismatch", updated.ReconciliationStatus);
        Assert.Contains("型号", updated.ReconciliationNote);
        Assert.Contains("品牌", updated.ReconciliationNote);
        Assert.DoesNotContain("物料编码", updated.ReconciliationNote);
    }

    [Fact]
    public async Task ApplyingMaterialCode_ClearsStaleMismatch_WhenCodeModelAndBrandMatchApprovedMaster()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var workflow = new PdmWorkflowService(
            repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System,
            materialRepository: materials);
        var initial = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = initial.UnclassifiedItems.First(item => item.SourceDocumentId.HasValue);
        var sourceDocument = await repository.FindDocumentAsync(pending.SourceDocumentId!.Value, default) ?? throw new InvalidOperationException();
        if (!string.IsNullOrWhiteSpace(sourceDocument.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(sourceDocument.Id, "admin", "测试准备", default);
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        var properties = StandardMaterialProperties("01020014733", "SHF20", "美亚特");
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/material-identity.sldprt", 10, new string('C', 64), DateTimeOffset.UtcNow),
            "料号一一对应测试", properties, snapshot, [], [], ForceVersion: true), default);
        await AddApprovedStandardMaterialAsync(materials, "01020014733", "SHF20", "美亚特");
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var sourceItem = generated.StandardItems.First(item => item.SourceDocumentId == sourceDocument.Id);
        var stale = sourceItem with
        {
            ReconciliationStatus = "ManualOverrideMismatch",
            ReconciliationNote = "BOM维护值与最新图档源数据不一致：物料编码。"
        };
        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.Standard,
            generated.StandardItems.Select(item => item.Id == stale.Id ? stale : item).ToArray(),
            default);

        var updated = await workflow.ApplyMaterialCodeToBomAsync(
            ProjectId, stale.Id, "01020014733", "admin", default);

        Assert.Equal("SourceMatched", updated.ReconciliationStatus);
        Assert.DoesNotContain("不一致", updated.ReconciliationNote);
    }

    [Theory]
    [InlineData("", null, false, null, null)]
    [InlineData("", null, false, "人工型号", "型号")]
    [InlineData("01020014733", null, false, null, "物料编码")]
    [InlineData("01020014733", "美亚特", false, null, null)]
    [InlineData("01020014733", "其他品牌", false, null, "品牌")]
    [InlineData("01020014733", "其他品牌", true, null, "物料编码、品牌")]
    public async Task MechanicalBomReconcile_ReportsDifferencesOnlyWhenComparisonHasAReference(
        string code, string? masterBrand, bool archived, string? maintainedModel, string? difference)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        var workflow = new PdmWorkflowService(
            repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System,
            materialRepository: materials);
        var initial = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = initial.UnclassifiedItems.First(item => item.SourceDocumentId.HasValue);
        var sourceDocument = await repository.FindDocumentAsync(pending.SourceDocumentId!.Value, default) ?? throw new InvalidOperationException();
        if (!string.IsNullOrWhiteSpace(sourceDocument.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(sourceDocument.Id, "admin", "测试准备", default);
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/material-master-comparison.sldprt", 10, new string('D', 64), DateTimeOffset.UtcNow),
            "料品主档对账测试", StandardMaterialProperties(code, "SHF20", "美亚特"), snapshot, [], [], ForceVersion: true), default);
        if (masterBrand is not null)
            await AddApprovedStandardMaterialAsync(materials, code, "SHF20", masterBrand);
        if (archived)
        {
            var material = await materials.FindMaterialByCodeAsync(code, default) ?? throw new InvalidOperationException();
            await materials.ArchiveMaterialAsync(material.Id, material.RowVersion, "admin", DateTimeOffset.UtcNow, default);
        }

        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var item = generated.StandardItems.First(candidate => candidate.SourceDocumentId == sourceDocument.Id);
        if (maintainedModel is not null)
        {
            var maintained = item with { Specification = maintainedModel, IsManuallyOverridden = true };
            await repository.ReplaceBomAsync(ProjectId, BomKind.Standard,
                generated.StandardItems.Select(candidate => candidate.Id == maintained.Id ? maintained : candidate).ToArray(), default);
            generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
            item = generated.StandardItems.First(candidate => candidate.SourceDocumentId == sourceDocument.Id);
        }

        if (difference is null)
        {
            Assert.NotEqual("ManualOverrideMismatch", item.ReconciliationStatus);
            Assert.DoesNotContain("不一致", item.ReconciliationNote ?? string.Empty);
        }
        else
        {
            Assert.Equal("ManualOverrideMismatch", item.ReconciliationStatus);
            Assert.EndsWith($"不一致：{difference}。", item.ReconciliationNote);
        }
    }

    [Fact]
    public async Task CadPropertyWriteback_IsQueuedOnlyAfterBomIsExplicitlySaved()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);
        var sourceDocument = await repository.FindDocumentAsync(pending.SourceDocumentId!.Value, default) ?? throw new InvalidOperationException();
        if (!string.IsNullOrWhiteSpace(sourceDocument.CheckedOutBy))
            await repository.ForceReleaseCheckoutAsync(sourceDocument.Id, "admin", "测试准备", default);
        await repository.CheckoutAsync(sourceDocument.Id, "admin", default);
        var snapshot = await repository.GetLatestReferenceSnapshotAsync(ProjectId, default) ?? throw new InvalidOperationException();
        await repository.CheckInVersionAsync(sourceDocument.Id, "admin", new DocumentVersionCommit(
            new StoredFile("versions/source.sldprt", 10, new string('A', 64), DateTimeOffset.UtcNow),
            "测试版本", new Dictionary<string, string?>(), snapshot, [], [], ForceVersion: true), default);

        var maintained = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind", "material", "isWearPart"], BomKind.NonStandard, Material: "6061", IsWearPart: true),
            "admin", UserRole.Administrator, default));

        Assert.True(maintained.IsWearPart);
        Assert.Equal(CadPropertyWritebackStatus.PendingSave, maintained.PropertyWritebackStatus);
        Assert.Empty(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));

        var current = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        var saved = await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard, current.Select(item => new BomItemInput(
            item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material, item.Specification, item.Revision, item.IsComplete,
            item.SourceDocumentId, item.SourceConfiguration, item.Remark, item.Brand, item.SurfaceTreatment, item.Weight,
            item.IsPendingClassification, item.IsManualUnmatched, item.IsManuallyRetained, IsWearPart: item.IsWearPart)).ToArray(),
            "admin", UserRole.Administrator, default);

        Assert.Equal(CadPropertyWritebackStatus.Pending, saved.Single(item => item.Id == maintained.Id).PropertyWritebackStatus);
        var writeback = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        Assert.Equal(maintained.Id, writeback.BomItemId);
        Assert.Equal(CadPropertyWritebackStatus.Pending, writeback.Status);
        Assert.Equal("是", writeback.Properties["易损件"]);
    }

    [Fact]
    public async Task BatchWearPartUpdate_KeepsManualRowsLocalAndRequiresAnExplicitValue()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var manual = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Standard, 1, "MANUAL-WEAR", "人工易损件", 1, "001", null, "M1", "W1", true)
        {
            Source = "Manual",
            IsWearPart = false
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [manual], default);

        var updated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(ProjectId,
            new BatchUpdateBomItemsCommand([manual.Id], ["isWearPart"], IsWearPart: true),
            "admin", UserRole.Administrator, default));

        Assert.True(updated.IsWearPart);
        Assert.Empty(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.BatchUpdateBomItemsAsync(ProjectId,
            new BatchUpdateBomItemsCommand([manual.Id], ["isWearPart"]),
            "admin", UserRole.Administrator, default));
        Assert.Equal("易损件必须选择是或否。", exception.Message);
    }

    [Fact]
    public async Task RestoreBomItemsFromSource_RestoresDrawingFieldsAndKeepsClassificationAndOrder()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);
        var classified = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["kind"], BomKind.NonStandard),
            "admin", UserRole.Administrator, default));
        var source = Assert.Single(await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default),
            item => item.SourceDocumentId == classified.SourceDocumentId && item.SourceConfiguration == classified.SourceConfiguration);

        await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([classified.Id], ["name", "material", "quantity", "revision"],
                Name: source.Name + "-人工修改", Material: "人工材质", Quantity: source.Quantity + 3, Revision: "W999"),
            "admin", UserRole.Administrator, default);
        var writebacksBeforeRestore = await repository.ListCadPropertyWritebacksAsync(ProjectId, default);

        var restored = Assert.Single(await workflow.RestoreBomItemsFromSourceAsync(
            ProjectId, new RestoreBomItemsFromSourceCommand([classified.Id]), "admin", UserRole.Administrator, default));
        var writebacksAfterRestore = await repository.ListCadPropertyWritebacksAsync(ProjectId, default);

        Assert.Equal(BomKind.NonStandard, restored.Kind);
        Assert.Equal(classified.Sequence, restored.Sequence);
        Assert.Equal(source.Name, restored.Name);
        Assert.Equal(source.Material, restored.Material);
        Assert.Equal(source.Quantity + 3, restored.Quantity);
        Assert.Equal(source.Revision, restored.Revision);
        Assert.True(restored.IsManuallyOverridden);
        Assert.Equal("SourceMatched", restored.ReconciliationStatus);
        Assert.DoesNotContain("物料分类", restored.ReconciliationNote);
        Assert.Equal(writebacksBeforeRestore.Count, writebacksAfterRestore.Count);
        Assert.Contains("BOM分类与排序保持不变", restored.ReconciliationNote);
    }

    [Fact]
    public async Task RestoreBomItemsFromSource_RejectsManualItemsWithoutDrawingSource()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var standard = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).ToList();
        var manual = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Standard, standard.Count + 1,
            "MANUAL-RESTORE", "人工新增物料", 1, "个", null, null, "W1", true) { Source = "Manual" };
        standard.Add(manual);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, standard, default);

        var exception = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.RestoreBomItemsFromSourceAsync(
            ProjectId, new RestoreBomItemsFromSourceCommand([manual.Id]), "admin", UserRole.Administrator, default));

        Assert.Contains("没有图档源数据", exception.Message);
    }

    [Fact]
    public async Task ReclassifyBomItemsFromSource_PreviewsThenAtomicallyMovesAndRestoresSourceFields()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var generated = await workflow.GenerateMechanicalBomAsync(ProjectId, true, "admin", UserRole.Administrator, default);
        var pending = generated.UnclassifiedItems.First(item => item.IsPendingClassification && item.SourceDocumentId.HasValue);
        var source = Assert.Single(await workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default),
            item => item.SourceDocumentId == pending.SourceDocumentId && item.SourceConfiguration == pending.SourceConfiguration);
        await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([pending.Id], ["name"], Name: source.Name + "-错误维护值"),
            "admin", UserRole.Administrator, default);

        var command = new ReclassifyBomItemsFromSourceCommand([pending.Id], BomKind.Standard);
        var preview = await workflow.PreviewBomSourceReclassificationAsync(ProjectId, command, "admin", UserRole.Administrator, default);
        var previewItem = Assert.Single(preview.Items);
        Assert.Equal(BomKind.Unclassified, previewItem.CurrentKind);
        Assert.Equal(BomKind.Standard, previewItem.TargetKind);
        Assert.DoesNotContain("物料名称", previewItem.ChangedFields);

        var updated = Assert.Single(await workflow.ReclassifyBomItemsFromSourceAsync(
            ProjectId, command, "admin", UserRole.Administrator, default));
        Assert.Equal(BomKind.Standard, updated.Kind);
        Assert.Equal(source.Name, updated.Name);
        Assert.Equal(source.DrawingNumber, updated.DrawingNumber);
        Assert.Equal(CadPropertyWritebackStatus.PendingSave, updated.PropertyWritebackStatus);
        Assert.DoesNotContain((await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default)), item => item.Id == pending.Id);
        Assert.Contains((await repository.GetBomAsync(ProjectId, BomKind.Standard, default)), item => item.Id == pending.Id);
    }

    [Fact]
    public async Task CadPropertyWritebackQueue_SupersedesPendingRequestAndTracksCompletion()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var bomItem = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First();
        var document = (await repository.ListDocumentsAsync(ProjectId, default)).First();
        var first = new CadPropertyWriteback(Guid.NewGuid(), ProjectId, bomItem.Id, document.Id, "默认", Guid.NewGuid(), "W1",
            new Dictionary<string, string?> { ["物料分类"] = "标准件" }, CadPropertyWritebackStatus.Pending, "admin", DateTimeOffset.UtcNow);
        await repository.EnqueueCadPropertyWritebackAsync(first, default);
        var second = first with { Id = Guid.NewGuid(), RequestedAt = DateTimeOffset.UtcNow.AddSeconds(1) };

        await repository.EnqueueCadPropertyWritebackAsync(second, default);
        var all = await repository.ListCadPropertyWritebacksAsync(ProjectId, default);

        Assert.Equal(CadPropertyWritebackStatus.Superseded, all.Single(item => item.Id == first.Id).Status);
        Assert.Equal(CadPropertyWritebackStatus.Pending, all.Single(item => item.Id == second.Id).Status);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateCadPropertyWritebackAsync(first.Id, CadPropertyWritebackStatus.InProgress, null, null, default));
        var completed = await repository.UpdateCadPropertyWritebackAsync(second.Id, CadPropertyWritebackStatus.Succeeded, Guid.NewGuid(), null, default);
        Assert.Equal(CadPropertyWritebackStatus.Succeeded, completed.Status);
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.UpdateCadPropertyWritebackAsync(second.Id, CadPropertyWritebackStatus.InProgress, null, null, default));
    }

    [Fact]
    public async Task IndependentBomVersions_OnlyChangedBomAdvancesAndBaselinePinsAllThree()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-VERSION", "版本测试电气件", 1, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);

        var first = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-INDEPENDENT-{Guid.NewGuid():N}", "ECN-001", "首次建立三套独立BOM", "未指定", null,
            "admin", "admin", "admin", UserRole.Administrator, default);
        first = await PublishAsync(workflow, first);
        var firstBaseline = Assert.Single(await repository.ListManufacturingBomBaselinesAsync(ProjectId, default));
        Assert.Equal("BL-PRJ-2026-018-0-001", firstBaseline.Label);
        Assert.Equal(first.StandardBomVersionId, firstBaseline.StandardBomVersionId);
        Assert.Equal(first.NonStandardBomVersionId, firstBaseline.NonStandardBomVersionId);
        Assert.Equal(first.ElectricalBomVersionId, firstBaseline.ElectricalBomVersionId);

        var standard = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard, standard.Select((item, index) => new BomItemInput(
            index + 1, item.DrawingNumber, item.Name, item.Quantity + 1, item.Unit, item.Material, item.Specification, item.Revision, true,
            SourceDocumentId: item.SourceDocumentId, SourceConfiguration: item.SourceConfiguration, Remark: item.Remark,
            Brand: item.Brand, SurfaceTreatment: item.SurfaceTreatment, Weight: item.Weight)).ToArray(),
            "admin", UserRole.Administrator, default);

        var second = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-INDEPENDENT-{Guid.NewGuid():N}", "ECN-002", "标准件数量调整", "未指定", null,
            "admin", "admin", "admin", UserRole.Administrator, default);
        second = await PublishAsync(workflow, second);
        var baselines = await repository.ListManufacturingBomBaselinesAsync(ProjectId, default);
        Assert.Equal(2, baselines.Count);
        Assert.NotEqual(first.StandardBomVersionId, second.StandardBomVersionId);
        Assert.Equal(first.NonStandardBomVersionId, second.NonStandardBomVersionId);
        Assert.Equal(first.ElectricalBomVersionId, second.ElectricalBomVersionId);
        var versionHistory = await repository.ListBomVersionsAsync(ProjectId, null, default);
        Assert.All(versionHistory, version => Assert.Contains("-PRJ-2026-018-0-", version.Label));
        Assert.Equal("ECN-001", versionHistory.Single(version => version.Id == first.NonStandardBomVersionId).ChangeNumber);
        Assert.Equal("ECN-001", versionHistory.Single(version => version.Id == first.ElectricalBomVersionId).ChangeNumber);
        Assert.Equal(BomValidationFieldCatalog.ElectricalDefaults,
            versionHistory.Single(version => version.Id == first.ElectricalBomVersionId).ValidationRequiredFields);
        Assert.Contains(baselines, baseline => baseline.ReleasePackageId == second.Id
            && baseline.StandardBomVersionId == second.StandardBomVersionId
            && baseline.NonStandardBomVersionId == second.NonStandardBomVersionId
            && baseline.ElectricalBomVersionId == second.ElectricalBomVersionId);
    }

    [Fact]
    public async Task EcnReview_LocksSubmittedRowsAcrossThreeKindsUntilWithdrawn()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-LOCK", "锁定测试电气件", 1, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-LOCK-{Guid.NewGuid():N}", "ECN-LOCK", "审批期间锁定", "未指定", null,
            "admin", "admin", "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        var exception = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.ReplaceBomAsync(
            ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-LOCK", "锁定测试电气件", 2, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default));
        Assert.Contains("未锁定物料", exception.Message);

        await workflow.WithdrawReleasePackageAsync(package.Id, "admin", UserRole.Administrator, "继续修改", default);
        var changed = await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-LOCK", "锁定测试电气件", 2, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);
        Assert.Equal(2, Assert.Single(changed).Quantity);
    }

    [Fact]
    public async Task ScopedEmergencyRoles_AreIndependentAndFrozenWhenPackageIsCreated()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository, designLead: "standardization-supervisor");
        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with {
            Standard = settings.ApprovalWorkflows.Standard! with { EmergencyRoleCodes = ["Administrator"] },
            Electrical = settings.ApprovalWorkflows.Electrical with { EmergencyRoleCodes = [] }
        } }, default);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        var current = package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder).First();
        var last = package.ApprovalTasks.OrderBy(task => task.StepOrder).Last();
        Assert.Equal(ApprovalStage.MainDesigner, current.Stage);
        Assert.Equal("standardization-supervisor", current.Assignee);
        await repository.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with {
            Standard = settings.ApprovalWorkflows.Standard! with { EmergencyRoleCodes = [] }
        } }, default);
        Assert.True(await workflow.CanEmergencyDecideAsync(current.Id, "admin", UserRole.Administrator, default));
        Assert.False(await workflow.CanEmergencyDecideAsync(last.Id, "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.EmergencyDecideAsync(current.Id, "admin", UserRole.Administrator, ApprovalDecision.Approved, "", default));
        package = await workflow.EmergencyDecideAsync(current.Id, "admin", UserRole.Administrator, ApprovalDecision.Approved, "审核人出差", default);
        Assert.True(package.ApprovalTasks.Single(task => task.Id == current.Id).IsEmergencySubstitute);
        Assert.Null(package.ApprovalTasks.Single(task => task.Id == last.Id).Decision);
    }

    [Fact]
    public async Task ScopedStandardReview_UsesVersionedStandardChainAndLocksOnlySubmittedStandardRows()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository, designLead: "standardization-supervisor");
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "SHOULD-NOT-APPLY", "SHOULD-NOT-APPLY",
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        Assert.StartsWith("RP-PRJ-2026-018-0-", package.Number);
        Assert.StartsWith("S-PRJ-2026-018-0-B", package.StandardBomRevision);
        Assert.Equal(package.Number, package.ChangeNumber);
        Assert.Equal("未指定", package.EffectiveSerialFrom);
        Assert.Null(package.EffectiveSerialTo);
        Assert.Equal(string.Empty, package.ChangeReason);
        Assert.Equal(ReleaseScope.StandardFormal, package.Scope);
        Assert.Equal("standard-release", package.WorkflowCode);
        Assert.Equal(3, package.ApprovalTasks.Count);
        Assert.Equal("admin", package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MechanicalEngineer).Assignee);
        Assert.Equal("standardization-supervisor", package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MainDesigner).Assignee);
        Assert.Equal("mechanical-supervisor", package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MechanicalSupervisor).Assignee);
        Assert.False(package.LocksDocuments);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(ApprovalDecision.Approved, package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MechanicalEngineer).Decision);

        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-SCOPE", "独立电气件", 1, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);
        var standard = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var locked = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.ReplaceBomAsync(
            ProjectId, BomKind.Standard, standard.Select(item => new BomItemInput(item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material, item.Specification, item.Revision, true)).ToArray(),
            "admin", UserRole.Administrator, default));
        Assert.Contains("未锁定物料", locked.Message);

        var mainDesigner = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MainDesigner);
        package = await workflow.EmergencyDecideAsync(mainDesigner.Id, "admin", UserRole.Administrator, ApprovalDecision.Approved, "长交期采购窗口即将关闭", default);
        Assert.True(package.ApprovalTasks.Single(task => task.Id == mainDesigner.Id).IsEmergencySubstitute);
        var supervisor = package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.MechanicalSupervisor);
        package = await workflow.DecideAsync(supervisor.Id, supervisor.Assignee, UserRole.Approver, ApprovalDecision.Approved, "机械主管批准", default);
        Assert.Equal(ReleasePackageState.Published, package.State);
        Assert.Empty(await repository.ListManufacturingBomBaselinesAsync(ProjectId, default));

        var invalidNextFormal = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "重复正式发布", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("后续只能发起增补/变更", invalidNextFormal.Message);
    }

    [Fact]
    public async Task ReleasedSnapshot_RefreshesStaleCompletenessFlag()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        // 模拟旧数据：工作区行本身资料齐全，但库里存着过期的 is_complete=false（校验口径调整前写入的旧值）。
        var standard = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).ToArray();
        var staleId = standard[0].Id;
        var staled = standard.Select(item => item.Id == staleId ? item with { IsComplete = false } : item).ToArray();
        await repository.ApplyBomBatchAsync(
            ProjectId, staled,
            (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).ToArray(),
            (await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default)).ToArray(),
            (await repository.GetBomAsync(ProjectId, BomKind.Electrical, default)).ToArray(),
            (await repository.GetBomAsync(ProjectId, BomKind.Virtual, default)).ToArray(),
            (await repository.GetBomAsync(ProjectId, BomKind.ComponentDrawing, default)).ToArray(),
            [], [], default);
        Assert.False((await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).Single(item => item.Id == staleId).IsComplete);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        // 发布快照必须带当前口径的完整性，否则U9C同步会一直报"尚未完成分类或料号确认"。
        Assert.True(package.StandardBomSnapshot.Single(item => item.Id == staleId).IsComplete);
    }

    [Fact]
    public async Task ScopedFormal_UnnumberedItemsCanBeSelectedIndependently()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var original = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).First();
        var selected = original with { DrawingNumber = "" };
        var deferred = new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 2, "", "暂不发布件", 1, "个", null, "B", "W1", true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, [selected, deferred], default);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "", "未指定", null,
            ReleaseScope.NonStandardWithDrawing, [selected.Id], "admin", UserRole.Administrator, default);
        Assert.Equal(selected.Id, Assert.Single(package.NonStandardBomSnapshot).Id);
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default)).Count);
    }

    [Fact]
    public async Task ScopedStandardFormal_SelectsWholeMaterialGroupsAndDefersTheRestToSupplement()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItemInput(1, "STD-FORMAL-A", "正式发布A-1", 1, "个", null, "M1", "W1", true),
            new BomItemInput(2, "STD-FORMAL-A", "正式发布A-2", 2, "个", null, "M1", "W1", true),
            new BomItemInput(3, "STD-FORMAL-B", "延后发布B", 1, "个", null, "M2", "W1", true)
        ], "admin", UserRole.Administrator, default);
        var standard = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var groupA = standard.Where(item => item.DrawingNumber == "STD-FORMAL-A").ToArray();
        var itemB = standard.Single(item => item.DrawingNumber == "STD-FORMAL-B");

        var partialGroup = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "", "未指定", null,
            ReleaseScope.StandardFormal, [groupA[0].Id], "admin", UserRole.Administrator, default));
        Assert.Contains("必须整组选择", partialGroup.Message);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "", "未指定", null,
            ReleaseScope.StandardFormal, groupA.Select(item => item.Id).ToArray(), "admin", UserRole.Administrator, default);
        Assert.Equal(groupA.Select(item => item.Id), package.SelectedBomItemIds);
        Assert.Equal(2, package.StandardBomSnapshot.Count);
        Assert.Equal(3, (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).Count);

        package = await workflow.UpdateReleasePackageDraftAsync(
            package.Id, "调整本次发布范围", [itemB.Id], null,
            "admin", UserRole.Administrator, default);
        Assert.Equal([itemB.Id], package.SelectedBomItemIds);
        Assert.Equal(itemB.Id, Assert.Single(package.StandardBomSnapshot).Id);

        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
        Assert.Equal(ReleasePackageState.Published, package.State);

        var supplement = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.Equal(3, supplement.StandardBomSnapshot.Count);
        Assert.Contains(supplement.StandardBomSnapshot, item => item.DrawingNumber == "STD-FORMAL-A");
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public async Task SupplementSelectsOnlyChangedInstancesAndRetainsQuantitiesAcrossLaterReleases(BomKind kind, ReleaseScope formalScope, ReleaseScope changeScope)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        if (kind == BomKind.Electrical) await SetElectricalProjectCompanyAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var old = (await repository.GetBomAsync(ProjectId, kind, default)).First() with { Quantity = 1, EngineeringKitReferenceId = Guid.NewGuid() };
        await repository.ReplaceBomAsync(ProjectId, kind, [old], default);
        var formal = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "", "未指定", null, formalScope, [old.Id], "admin", UserRole.Administrator, default));
        var addedId = Guid.NewGuid();
        var added = old with { Id = addedId, ReleaseTrackingId = addedId, Quantity = 5, EngineeringKitReferenceId = Guid.NewGuid() };
        await repository.ReplaceBomAsync(ProjectId, kind, [added, old], default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            changeScope, [added.Id], "admin", UserRole.Administrator, default);
        draft = await workflow.UpdateReleasePackageDraftAsync(draft.Id, "设计问题 / 设计变更", [added.Id], null, "admin", UserRole.Administrator, default);
        var change = await PublishThroughAllStepsAsync(workflow, draft);
        IReadOnlyList<BomItem> Snapshot(ReleasePackage package) => kind == BomKind.Standard ? package.StandardBomSnapshot : package.ElectricalBomSnapshot;
        Assert.Equal(1, Snapshot(formal).Sum(item => item.Quantity));
        Assert.Equal(6, Snapshot(change).Sum(item => item.Quantity));
        Assert.Equal([added.Id], change.SelectedBomItemIds);
        var nextId = Guid.NewGuid();
        var next = added with { Id = nextId, ReleaseTrackingId = nextId, Quantity = 2, EngineeringKitReferenceId = Guid.NewGuid() };
        await repository.ReplaceBomAsync(ProjectId, kind, [next, added, old], default);
        var subsequent = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null, changeScope, [next.Id], "admin", UserRole.Administrator, default));
        Assert.Equal(8, Snapshot(subsequent).Sum(item => item.Quantity));
        Assert.Equal(6, Snapshot(change).Sum(item => item.Quantity));
    }

    [Fact]
    public async Task ReleaseSetsFreezeDemandAndOnlyIssueNewSetsOnSupplement()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var row = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with { Quantity = 2 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [row], default);
        await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 5, 1, "admin", UserRole.Administrator, default);
        Task<ReleasePackage> Create(ReleaseScope scope, int sets, int publishedSets) => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", scope == ReleaseScope.StandardFormal ? "" : "设计问题 / 设计变更", "未指定", null,
            scope, [row.Id], "admin", UserRole.Administrator, default, releaseSets: sets, expectedPublishedSets: publishedSets);
        await Assert.ThrowsAsync<PdmRuleException>(() => Create(ReleaseScope.StandardFormal, 6, 0));
        var formal = await PublishThroughAllStepsAsync(workflow, await Create(ReleaseScope.StandardFormal, 2, 0));
        Assert.Equal(new ReleaseSetSelection(5, 0, 2, null), formal.SetSelection);
        Assert.Equal(4m, Assert.Single(BomReleaseAggregation.BuildForHistory(formal, []).PurchaseDemand).Quantity);
        await Assert.ThrowsAsync<PdmConflictException>(() => Create(ReleaseScope.StandardSupplement, 1, 1));
        await Assert.ThrowsAsync<PdmRuleException>(() => Create(ReleaseScope.StandardSupplement, 4, 2));
        var supplement = await Create(ReleaseScope.StandardSupplement, 1, 2);
        var updated = await workflow.UpdateReleasePackageDraftAsync(supplement.Id, "设计问题 / 设计变更", [row.Id], null,
            "admin", UserRole.Administrator, default, releaseSets: 1, expectedPublishedSets: 2);
        Assert.Equal(3, updated.WholeSetMultiplier);
        Assert.Equal(new ReleaseSetSelection(5, 2, 1, formal.Id), updated.SetSelection);
        var released = await PublishThroughAllStepsAsync(workflow, updated);
        Assert.Equal(2m, Assert.Single(BomReleaseAggregation.BuildForHistory(released, [formal]).PurchaseDemand).Quantity);
        Assert.Equal(2, (await repository.FindReleasePackageAsync(formal.Id, default))!.WholeSetMultiplier);
    }

    [Fact]
    public async Task BomMultiplierIsVersionedAndRequiresAllChangesBeforeCreatingOrSubmittingSupplement()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var first = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with { Quantity = 1 };
        var second = first with { Id = Guid.NewGuid(), DrawingNumber = "MULTIPLIER-SECOND", Quantity = 2 };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [first, second], default);
        var ids = new[] { first.Id, second.Id };
        var formal = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "", "未指定", null, ReleaseScope.StandardFormal, ids, "admin", UserRole.Administrator, default));
        var updated = await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 2, 1, "admin", UserRole.Administrator, default);
        Assert.Equal(2, updated.WholeSetMultiplier);
        Assert.Equal(1, formal.WholeSetMultiplier);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 3, 1, "admin", UserRole.Administrator, default));
        var incomplete = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null, ReleaseScope.StandardSupplement, [first.Id], "admin", UserRole.Administrator, default, wholeSetMultiplier: 2));
        Assert.Contains("全部受影响", incomplete.Message);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardSupplement, ids, "admin", UserRole.Administrator, default, wholeSetMultiplier: 2);
        Assert.Equal(3, draft.StandardBomSnapshot.Sum(item => item.Quantity));
        await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 3, 2, "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default));
        draft = await workflow.UpdateReleasePackageDraftAsync(draft.Id, "设计问题 / 设计变更", ids, null, "admin", UserRole.Administrator, default, wholeSetMultiplier: 3);
        var published = await PublishThroughAllStepsAsync(workflow, draft);
        Assert.Equal(9, published.StandardBomSnapshot.Sum(item => item.Quantity) * published.WholeSetMultiplier);
        Assert.Equal(1, formal.WholeSetMultiplier);
    }

    [Fact]
    public async Task BomMultiplierDefaultsToCurrentProjectQuantityAndManualOverrideSurvivesLaterSaves()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var parent = await repository.CreateNumberedProjectAsync(new(
            Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "倍率主项目", null, null, 7, "engineer", @"D:\PDM\Vault", @"D:\PDM\Release"), default);
        var project = await repository.CreateSubprojectAsync(new(parent.Id, "倍率子项目", null, 3), default);
        var projectId = project.Id;
        UpdateProjectDetailsCommand Details(int quantity) => new(project.OrganizationId, project.ProjectTypeCode, project.EquipmentTypeCode,
            null, project.Name, project.ProjectAlias, project.SignedDate, quantity);
        var items = await repository.GetBomAsync(projectId, BomKind.Standard, default);
        var draft = await repository.SaveBomDraftAsync(projectId, BomKind.Standard, items, "admin", default);
        Assert.Equal(3, draft.WholeSetMultiplier);
        Assert.False(draft.IsMultiplierOverridden);
        await repository.SetBomVersionStateAsync([draft.Id], BomVersionState.Released, "admin", DateTimeOffset.UtcNow, default);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var manual = await workflow.UpdateBomMultiplierAsync(projectId, BomKind.Standard, 5, 3, "admin", UserRole.Administrator, default);
        Assert.True(manual.IsMultiplierOverridden);
        await repository.UpdateProjectDetailsAsync(projectId, Details(4), default);
        var saved = await repository.SaveBomDraftAsync(projectId, BomKind.Standard, items, "admin", default);
        Assert.Equal(5, saved.WholeSetMultiplier);
        Assert.True(saved.IsMultiplierOverridden);
        Assert.Equal(3, (await repository.FindBomVersionAsync(projectId, draft.Id, default))!.WholeSetMultiplier);
    }

    [Fact]
    public async Task LongLeadUsesBomTotalCapacityAndFormalOnlyIssuesTheRemainingTotal()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var first = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First() with { Quantity = 0.5m };
        var secondId = Guid.NewGuid();
        var second = first with { Id = secondId, ReleaseTrackingId = secondId, Quantity = 1.5m };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [first, second], default);
        await workflow.UpdateBomMultiplierAsync(ProjectId, BomKind.Standard, 3, 1, "admin", UserRole.Administrator, default);
        var early = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "", "未指定", null, ReleaseScope.StandardLongLead, [first.Id, second.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid,decimal>{{first.Id,1.5m},{second.Id,3.5m}}));
        Assert.Equal(1, early.WholeSetMultiplier);
        Assert.Equal(5, early.StandardBomSnapshot.Sum(item => item.Quantity));
        var formal = await PublishThroughAllStepsAsync(workflow, await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "", "未指定", null, ReleaseScope.StandardFormal, [first.Id,second.Id], "admin", UserRole.Administrator, default, wholeSetMultiplier:3));
        var quantities = BomReleaseAggregation.Build(formal, BomReleaseAggregation.PriorLongLeadItems(formal, [early]));
        Assert.Equal(6, quantities.ProductionStructure.Sum(item => item.Quantity));
        Assert.Equal(1, Assert.Single(quantities.PurchaseDemand).Quantity);
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).Sum(item => item.Quantity));
    }

    [Fact]
    public async Task ScopedStandardReview_IgnoresTransientReconciliationStateWhenSubmitting()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        var items = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var item = items.First();

        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.Standard,
            items.Select(current => current.Id == item.Id
                ? current with { PropertyWritebackStatus = CadPropertyWritebackStatus.Pending }
                : current).ToArray(),
            default);

        await repository.UpdateBomReconciliationAsync(
            ProjectId, item.Id, "Matched", "后台重新核对", "system", DateTimeOffset.UtcNow, default);

        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
    }

    [Fact]
    public async Task ScopedStandardReview_IgnoresAuxiliaryWearPartAndImpactChangesWhenSubmitting()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        var items = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);

        await repository.ReplaceBomAsync(
            ProjectId,
            BomKind.Standard,
            items.Select((item, index) => index == 0
                ? item with
                {
                    IsWearPart = !item.IsWearPart,
                    ImpactStage = ProjectPlanStage.Assembly,
                    IsManuallyOverridden = !item.IsManuallyOverridden,
                    PropertyWritebackStatus = CadPropertyWritebackStatus.Pending
                }
                : item).ToArray(),
            default);

        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
    }

    [Fact]
    public async Task PublishedBom_AuxiliaryEditsDoNotCreateSecondReleaseVersion()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
        Assert.Equal(ReleasePackageState.Published, package.State);
        var versionsBefore = (await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default))
            .Select(version => (version.Id, version.State)).OrderBy(version => version.Id).ToArray();
        var original = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First();

        var batchUpdated = Assert.Single(await workflow.BatchUpdateBomItemsAsync(
            ProjectId,
            new BatchUpdateBomItemsCommand([original.Id], ["isWearPart", "impactStage"], IsWearPart: !original.IsWearPart, ImpactStage: ProjectPlanStage.Assembly),
            "admin", UserRole.Administrator, default));
        Assert.Equal(!original.IsWearPart, batchUpdated.IsWearPart);
        Assert.Equal(ProjectPlanStage.Assembly, batchUpdated.ImpactStage);
        Assert.Equal(versionsBefore, (await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default))
            .Select(version => (version.Id, version.State)).OrderBy(version => version.Id).ToArray());

        var current = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard, current.Select(item => new BomItemInput(
            item.Sequence, item.DrawingNumber, item.Name, item.Quantity, item.Unit, item.Material, item.Specification, item.Revision, item.IsComplete,
            item.SourceDocumentId, item.SourceConfiguration, item.Remark, item.Brand, item.SurfaceTreatment, item.Weight,
            item.IsPendingClassification, item.IsManualUnmatched, item.IsManuallyRetained, item.Id, item.SourceInstancePath, item.ParentDrawingNumber,
            item.HeatTreatment, item.EngineeringKitReferenceId, item.EngineeringKitId, item.EngineeringKitRevisionId, item.EngineeringKitCode,
            item.EngineeringKitVersionNumber, item.EngineeringKitComponentId, item.EngineeringKitComponentOptional,
            IsWearPart: item.Id == original.Id ? original.IsWearPart : item.IsWearPart,
            ImpactStage: item.Id == original.Id ? ProjectPlanStage.Commissioning : item.ImpactStage)).ToArray(),
            "admin", UserRole.Administrator, default);

        Assert.Equal(versionsBefore, (await repository.ListBomVersionsAsync(ProjectId, BomKind.Standard, default))
            .Select(version => (version.Id, version.State)).OrderBy(version => version.Id).ToArray());
        var saved = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Standard, default), item => item.Id == original.Id);
        Assert.Equal(original.IsWearPart, saved.IsWearPart);
        Assert.Equal(ProjectPlanStage.Commissioning, saved.ImpactStage);
    }

    [Fact]
    public async Task ScopedStandardReview_IgnoresDatabaseOrderForOtherwiseIdenticalItemsWhenSubmitting()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var items = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default))
            .Select(item => item with { Sequence = 1 })
            .ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items.Reverse().ToArray(), default);
        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
    }

    [Fact]
    public async Task ScopedStandardReview_IgnoresEquivalentQuantityDecimalScaleWhenSubmitting()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var items = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default))
            .Select(item => item with { Quantity = 1.0m })
            .ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, items, default);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard,
            items.Select(item => item with { Quantity = 1.0000m }).ToArray(), default);
        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
    }

    [Fact]
    public async Task ScopedStandardReview_StillBlocksRealBomChangesWhenSubmitting()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        var items = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var changed = items.Select((item, index) => index == 0 ? item with { Quantity = item.Quantity + 1 } : item).ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, changed, default);

        var conflict = await Assert.ThrowsAsync<PdmConflictException>(() =>
            workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("标准件BOM在发布包创建后已变化", conflict.Message);
    }

    [Fact]
    public async Task ApprovedCategoryBom_AutomaticallyCreatesCategoryAndMasterCodeApplications()
    {
        var time = TimeProvider.System;
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        var materials = new InMemoryMaterialRepository(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        await ConfigureU9ReadOnlyAsync(materials, time);
        var materialService = new MaterialService(materials, repository, new TestU9SecretProtector(), new ReadOnlyU9OpenApiClient(), time);
        var headerService = new BomHeaderService(
            repository, materials, materialService,
            new MaterialSyncBatchService(materials, repository, time), time);
        var workflow = new PdmWorkflowService(
            repository, new UnusedFileStorage(), new RecordingPublisher(), time, null, headerService);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);

        Assert.Equal(ReleasePackageState.Published, package.State);
        await headerService.ProcessAutomaticQueueAsync(default);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(
            ProjectId, MaterialCodeApplicationStatus.Pending, default));
        var applications = await materials.ListMaterialCodeApplicationsAsync(
            ProjectId, MaterialCodeApplicationStatus.Approved, default);
        Assert.Equal(2, applications.Count);
        Assert.Equal(
            [ProjectBomHeaderKind.Master, ProjectBomHeaderKind.Standard],
            applications.Select(application => application.BomHeaderKind).OrderBy(kind => kind).ToArray());

        var headers = await headerService.ListAsync(ProjectId, "admin", UserRole.Administrator, default);
        Assert.Equal(MaterialApprovalStatus.Approved, headers.Single(header => header.Kind == ProjectBomHeaderKind.Master).ApprovalStatus);
        Assert.Equal(MaterialApprovalStatus.Approved, headers.Single(header => header.Kind == ProjectBomHeaderKind.Standard).ApprovalStatus);
        Assert.Null(headers.Single(header => header.Kind == ProjectBomHeaderKind.Electrical).MaterialId);
        Assert.Equal(2, (await materials.ListRecentSyncBatchesAsync("admin", 10, default)).Sum(batch => batch.TotalCount));
    }

    [Fact]
    public async Task ScopedSupplement_GeneratesReadOnlyChangeNumber()
    {
        var time = new FixedTimeProvider(DateTimeOffset.Parse("2026-09-02T18:30:00Z"));
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), time);

        var formal = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        formal = await workflow.SubmitReleasePackageAsync(formal.Id, "admin", UserRole.Administrator, default);
        foreach (var task in formal.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            formal = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);

        var invalid = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "未配置原因", "SHOULD-NOT-APPLY", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("不是有效的具体原因", invalid.Message);

        var mixedPlannedOutside = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "其他 / custom-repair-replacement；设计问题 / 设计变更", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("分批发布", mixedPlannedOutside.Message);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, "MANUAL-VALUE-IGNORED", "设计问题 / 设计变更；客户原因 / 客户需求变更", "SHOULD-NOT-APPLY", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);

        Assert.StartsWith("RP-PRJ-2026-018-0-20260903-", package.Number);
        Assert.StartsWith("ECN-PRJ-2026-018-0-20260903-", package.ChangeNumber);
        Assert.NotEqual("MANUAL-VALUE-IGNORED", package.ChangeNumber);
        Assert.Equal("设计问题 / 设计变更；客户原因 / 客户需求变更", package.ChangeReason);
        Assert.Equal(["DesignChange", "RequirementChanged"], package.ChangeReasonSelections.Select(item => item.ReasonCode));

        var twoPlannedOutside = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(
            package.Id, "其他 / custom-repair-replacement；其他 / custom-loss-reorder", package.SelectedBomItemIds, null,
            "admin", UserRole.Administrator, default));
        Assert.Contains("分批发布", twoPlannedOutside.Message);
    }

    [Theory]
    [InlineData("物料问题 / custom-inventory", "临时库存替代")]
    [InlineData("其他 / custom-repair-replacement", "维修更换")]
    [InlineData("其他 / custom-loss-reorder", "丢失补订")]
    [InlineData("其他 / custom-scrap-remake", "报废补制")]
    public async Task CustomReasons_AreSelectableAndRemainFrozenAfterRemoval(string key, string label)
    {
        var time = new FixedTimeProvider(DateTimeOffset.Parse("2026-09-02T18:30:00Z"));
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), time);

        var formal = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        formal = await workflow.SubmitReleasePackageAsync(formal.Id, "admin", UserRole.Administrator, default);
        foreach (var task in formal.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            formal = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);

        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with {
            ReleaseChangeReasonTypes = [key], ReleaseChangeReasonLabels = new Dictionary<string, string> { [key] = label }
        }, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null, ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", key, "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        var parts = key.Split(" / ");
        Assert.Equal($"{parts[0]} / {label}", package.ChangeReason);
        Assert.Equal(parts[1], Assert.Single(package.ChangeReasonSelections).ReasonCode);
        await repository.UpdateSystemSettingsAsync(settings with { ReleaseChangeReasonTypes = [], ReleaseChangeReasonLabels = new Dictionary<string, string>() }, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(label, Assert.Single(package.ChangeReasonSelections).Reason);
    }

    [Fact]
    public async Task FormalSupplement_RequiresSpecificReasonsAndEnforcesSnapshottedCount()
    {
        var time = new MutableTimeProvider(DateTimeOffset.Parse("2026-09-02T18:30:00Z"));
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), time);
        var settings = await repository.GetSystemSettingsAsync(default);
        await workflow.UpdateSystemSettingsAsync(settings with
        {
            FormalSupplementPolicies = new(
                new FormalSupplementPolicy(1, 2),
                FormalSupplementPolicy.Default)
        }, "admin", UserRole.Administrator, default);

        var formal = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.True(formal.FormalSupplementPolicySnapshotted);
        Assert.Equal(1, formal.FormalSupplementMaximumCount);
        Assert.Equal(2, formal.FormalSupplementValidDays);
        formal = await PublishThroughAllStepsAsync(workflow, formal);

        var categoryOnly = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "物料问题", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("具体原因", categoryOnly.Message);
        var missingOther = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "其他", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("必须填写", missingOther.Message);

        var mixedPlannedOutside = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty,
            "正式补充；物料问题 / 交期不满足；其他 / 临时工艺补充", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("分批发布", mixedPlannedOutside.Message);

        var supplement = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty,
            "正式补充；物料问题 / 交期不满足", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.Equal(["FormalSupplement", "LeadTimeUnsatisfied"], supplement.ChangeReasonSelections.Select(item => item.ReasonCode));
        supplement = await PublishThroughAllStepsAsync(workflow, supplement);

        var exhausted = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "正式补充", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("1/1", exhausted.Message);

        var actualIssue = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "图纸问题 / 图纸错误", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.Equal("DrawingError", Assert.Single(actualIssue.ChangeReasonSelections).ReasonCode);
    }

    [Fact]
    public async Task FormalSupplement_TimeLimitDoesNotBlockActualIssueReasons()
    {
        var time = new MutableTimeProvider(DateTimeOffset.Parse("2026-09-02T18:30:00Z"));
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), time);
        var settings = await repository.GetSystemSettingsAsync(default);
        await workflow.UpdateSystemSettingsAsync(settings with
        {
            FormalSupplementPolicies = new(
                new FormalSupplementPolicy(null, 1),
                FormalSupplementPolicy.Default)
        }, "admin", UserRole.Administrator, default);
        var formal = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.StandardFormal, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        formal = await PublishThroughAllStepsAsync(workflow, formal);
        time.Advance(TimeSpan.FromDays(2));

        var expired = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "正式补充", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default));
        Assert.Contains("有效期已于", expired.Message);
        var issue = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "客户原因 / 客户未及时确认", "未指定", null,
            ReleaseScope.StandardSupplement, CurrentIds(repository, BomKind.Standard), "admin", UserRole.Administrator, default);
        Assert.Equal("ConfirmationDelayed", Assert.Single(issue.ChangeReasonSelections).ReasonCode);
    }

    [Fact]
    public async Task NonStandardFormalRelease_AsksToRefreshDraftWhenBomChangedAfterDraftCreation()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await ConfigureApprovalWorkflowsAsync(repository);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, completePropertyWriteback: true);

        // 先按人工维护数量（2）创建草稿，让发布快照固化下来。
        var inflated = (await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default))
            .Select(item => item with { Quantity = 2 })
            .ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, inflated, default);
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.NonStandardWithDrawing, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);

        // 草稿创建后再次修改当前BOM数量，仍应提示刷新草稿。
        var corrected = inflated.Select(item => item with { Quantity = 1 }).ToArray();
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, corrected, default);
        // 保存BOM会刷新草稿版本，但发布包里固化的快照仍是创建时的数量。
        await repository.SaveBomDraftAsync(ProjectId, BomKind.NonStandard, corrected, "admin", default);

        var blocked = await Assert.ThrowsAsync<PdmConflictException>(() =>
            workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default));

        Assert.Contains("发布草稿创建后已变化", blocked.Message);
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public async Task ManualQuantityChangePublishesNormallyWithoutChangingCad(BomKind kind, ReleaseScope formalScope, ReleaseScope changeScope)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        if (kind == BomKind.Electrical) await SetElectricalProjectCompanyAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        if (kind == BomKind.NonStandard) await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var items = (await repository.GetBomAsync(ProjectId, kind, default)).ToArray();
        items[0] = items[0] with { Quantity = 4, IsManuallyOverridden = true };
        await repository.ReplaceBomAsync(ProjectId, kind, items, default);
        async Task<ReleasePackage> Complete(ReleasePackage package)
        {
            package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
            await ConfirmMergedDrawingsAsync(repository, package);
            for (var step = 0; step < 10 && package.State != ReleasePackageState.Published; step++)
            {
                var task = package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder).First();
                await ConfirmMergedDrawingsAsync(repository, package);
                package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Administrator, ApprovalDecision.Approved, "数量变更审批通过", default);
            }
            Assert.Equal(ReleasePackageState.Published, package.State);
            return package;
        }
        var formal = await Complete(await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            formalScope, items.Select(item => item.Id).ToArray(), "admin", UserRole.Administrator, default));
        var referenceId = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))?.SnapshotId;
        var versionCounts = new Dictionary<Guid, int>();
        foreach (var document in await repository.ListDocumentsAsync(ProjectId, default))
            versionCounts[document.Id] = (await repository.ListDocumentVersionsAsync(document.Id, default)).Count;
        var modified = (await repository.GetBomAsync(ProjectId, kind, default)).ToArray();
        var index = Array.FindIndex(modified, item => item.Id == items[0].Id);
        modified[index] = modified[index] with { Quantity = 6, IsManuallyOverridden = true };
        await repository.ReplaceBomAsync(ProjectId, kind, modified, default);
        var change = await Complete(await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "设计问题 / 设计变更", "未指定", null,
            changeScope, [items[0].Id], "admin", UserRole.Administrator, default));
        IReadOnlyList<BomItem> Snapshot(ReleasePackage package) => kind switch {
            BomKind.Standard => package.StandardBomSnapshot, BomKind.NonStandard => package.NonStandardBomSnapshot, _ => package.ElectricalBomSnapshot
        };
        Assert.Equal(4, Snapshot(formal).Single(item => item.Id == items[0].Id).Quantity);
        Assert.Equal(6, Snapshot(change).Single(item => item.Id == items[0].Id).Quantity);
        Assert.Equal(6, (await repository.GetBomAsync(ProjectId, kind, default)).Single(item => item.Id == items[0].Id).Quantity);
        Assert.Equal(referenceId, (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))?.SnapshotId);
        foreach (var original in versionCounts)
            Assert.Equal(original.Value, (await repository.ListDocumentVersionsAsync(original.Key, default)).Count);
    }

    [Fact]
    public async Task NonStandardFormalRelease_SubmitsWhileDrawingPropertiesAreStillWritingBack()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await ConfigureApprovalWorkflowsAsync(repository);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow, completePropertyWriteback: false);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.NonStandardWithDrawing, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.Equal(ReleasePackageState.ProcessReview, package.State);
    }

    [Fact]
    public async Task ScopedRelease_AppliesSelectionToElectricalFormalAndSupplement()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        await SetElectricalProjectCompanyAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
        [
            new BomItemInput(1, "EL-SCOPE-A", "电气发布A", 1, "个", null, "M1", "W1", true),
            new BomItemInput(2, "EL-SCOPE-B", "电气发布B", 1, "个", null, "M2", "W1", true)
        ], "admin", UserRole.Administrator, default);
        var electrical = await repository.GetBomAsync(ProjectId, BomKind.Electrical, default);
        var itemA = electrical.Single(item => item.DrawingNumber == "EL-SCOPE-A");
        var itemB = electrical.Single(item => item.DrawingNumber == "EL-SCOPE-B");

        var standardItem = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).First();
        var wrongScope = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.ElectricalFormal, [standardItem.Id], "admin", UserRole.Administrator, default));
        Assert.Contains("不属于电气", wrongScope.Message);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, string.Empty, "未指定", null,
            ReleaseScope.ElectricalFormal, [itemA.Id], "admin", UserRole.Administrator, default);
        Assert.Equal([itemA.Id], package.SelectedBomItemIds);
        Assert.Equal(itemA.Id, Assert.Single(package.ElectricalBomSnapshot).Id);
        Assert.Equal(2, (await repository.GetBomAsync(ProjectId, BomKind.Electrical, default)).Count);
        package = await PublishThroughAllStepsAsync(workflow, package);
        Assert.Equal(ReleasePackageState.Published, package.State);

        var supplement = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "物料问题 / 交期不满足", "未指定", null,
            ReleaseScope.ElectricalSupplement, [itemB.Id], "admin", UserRole.Administrator, default);
        Assert.Equal([itemB.Id], supplement.SelectedBomItemIds);
        Assert.Equal(2, supplement.ElectricalBomSnapshot.Count);
        Assert.Contains(supplement.ElectricalBomSnapshot, item => item.Id == itemA.Id);
        Assert.Contains(supplement.ElectricalBomSnapshot, item => item.Id == itemB.Id);
        supplement = await PublishThroughAllStepsAsync(workflow, supplement);
        Assert.Equal(ReleasePackageState.Published, supplement.State);
        var released = (await repository.ListBomVersionsAsync(ProjectId, BomKind.Electrical, default))
            .First(version => version.Id == supplement.ElectricalBomVersionId);
        Assert.Equal(2, released.Items.Count);
    }

    [Fact]
    public async Task ElectricalReview_UsesPublisherAndStandardizationSupervisorWhenDraftIsCreated()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Electrical,
            [new BomItemInput(1, "EL-ORG", "组织审批测试电气件", 1, "个", null, "M18", "W1", true)],
            "admin", UserRole.Administrator, default);

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-ELECTRICAL-{Guid.NewGuid():N}", "ELE-001", "电气正式发布", "未指定", null,
            ReleaseScope.ElectricalFormal, CurrentIds(repository, BomKind.Electrical), "admin", UserRole.Administrator, default);

        Assert.Equal("admin", package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.HardwareEngineer).Assignee);
        Assert.Equal(2, package.ApprovalTasks.Count);
        Assert.Equal("standardization-supervisor", package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.StandardizationSupervisor).Assignee);
    }

    [Fact]
    public async Task LongLeadStandardRelease_PublishesSelectedControlledOutputWithoutManufacturingBaseline()
    {
        var time = TimeProvider.System;
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(time);
        var materials = new InMemoryMaterialRepository(time);
        await ConfigureApprovalWorkflowsAsync(repository);
        await ConfigureU9ReadOnlyAsync(materials, time);
        var materialService = new MaterialService(materials, repository, new TestU9SecretProtector(), new ReadOnlyU9OpenApiClient(), time);
        var headerService = new BomHeaderService(repository, materials, materialService,
            new MaterialSyncBatchService(materials, repository, time), time);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), time, null, headerService);
        var selected = (await repository.GetBomAsync(ProjectId, BomKind.Standard, default)).Take(1).Select(item => item.Id).ToArray();
        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-{Guid.NewGuid():N}", "LL-001", "长交期件提前采购", "未指定", null,
            ReleaseScope.StandardLongLead, selected, "admin", UserRole.Administrator, default);

        Assert.Equal(selected, package.SelectedBomItemIds);
        Assert.Single(package.StandardBomSnapshot);
        Assert.Null(package.StandardBomVersionId);
        Assert.False(package.CreatesManufacturingBaseline);
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
        Assert.Equal(ReleasePackageState.Published, package.State);
        Assert.Empty(await repository.ListManufacturingBomBaselinesAsync(ProjectId, default));
        await headerService.ProcessAutomaticQueueAsync(default);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(ProjectId, MaterialCodeApplicationStatus.Pending, default));
        var applications = await materials.ListMaterialCodeApplicationsAsync(ProjectId, MaterialCodeApplicationStatus.Approved, default);
        Assert.Equal(
            [ProjectBomHeaderKind.Master, ProjectBomHeaderKind.Standard],
            applications.Select(application => application.BomHeaderKind).OrderBy(kind => kind).ToArray());
    }

    [Fact]
    public async Task LongLeadStandardRelease_RejectsOverlappingActiveItemsButAllowsDifferentItems()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItemInput(1, "STD-LL-001", "长交期件A", 1, "个", null, "M1", "W1", true),
            new BomItemInput(2, "STD-LL-002", "长交期件B", 1, "个", null, "M2", "W1", true),
            new BomItemInput(3, "STD-LL-001", "长交期件A另一实例", 2, "个", null, "M1", "W1", true)
        ], "admin", UserRole.Administrator, default);
        var standard = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var firstItem = standard[0].Id;
        var secondItem = standard[1].Id;
        var sameMaterialInstance = standard[2].Id;

        var first = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-A-{Guid.NewGuid():N}", "LL-A", "第一批长交期件", "未指定", null,
            ReleaseScope.StandardLongLead, [firstItem], "admin", UserRole.Administrator, default);

        var conflict = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-B-{Guid.NewGuid():N}", "LL-B", "重复长交期件", "未指定", null,
            ReleaseScope.StandardLongLead, [firstItem], "admin", UserRole.Administrator, default));
        Assert.Contains(first.Number, conflict.Message);
        Assert.Contains("不能同时进入", conflict.Message);

        var sameMaterialConflict = await Assert.ThrowsAsync<PdmConflictException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-SAME-{Guid.NewGuid():N}", "LL-SAME", "同料号另一实例", "未指定", null,
            ReleaseScope.StandardLongLead, [sameMaterialInstance], "admin", UserRole.Administrator, default));
        Assert.Contains(first.Number, sameMaterialConflict.Message);

        var disjoint = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-C-{Guid.NewGuid():N}", "LL-C", "另一批长交期件", "未指定", null,
            ReleaseScope.StandardLongLead, [secondItem], "admin", UserRole.Administrator, default);
        Assert.Equal(new[] { secondItem }, disjoint.SelectedBomItemIds);
    }

    [Fact]
    public async Task LongLeadStandardRelease_AllowsRemainingQuantityAfterPartialPublicationButRejectsOverRelease()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItemInput(1, "STD-LL-PUBLISHED", "部分已发布长交期件", 4, "个", null, "M1", "W1", true),
            new BomItemInput(2, "STD-LL-NEW", "未发布长交期件", 1, "个", null, "M2", "W1", true)
        ], "admin", UserRole.Administrator, default);
        var standardItems = await repository.GetBomAsync(ProjectId, BomKind.Standard, default);
        var publishedItem = standardItems[0];
        var newItem = standardItems[1];
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, "RP-LONGLEAD-PUBLISHED", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(-1), "C:\\PDM\\Release\\long-lead")
        {
            Scope = ReleaseScope.StandardLongLead,
            SelectedBomItemIds = [publishedItem.Id],
            StandardBomSnapshot = [publishedItem with { Quantity = 1 }]
        }, default);
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, "RP-LONGLEAD-PUBLISHED-2", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow.AddMinutes(-30), DateTimeOffset.UtcNow.AddMinutes(-30), "C:\\PDM\\Release\\long-lead-2")
        {
            Scope = ReleaseScope.StandardLongLead,
            SelectedBomItemIds = [publishedItem.Id],
            StandardBomSnapshot = [publishedItem with { Quantity = 1 }]
        }, default);

        var overRelease = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-REPEAT-{Guid.NewGuid():N}", "LL-REPEAT", "同一物料再次长交期发布", "未指定", null,
            ReleaseScope.StandardLongLead, [publishedItem.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [publishedItem.Id] = 3 }));
        Assert.Contains("已提前发布2", overRelease.Message);
        Assert.Contains("超过剩余可发布数量2", overRelease.Message);

        var remaining = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-REMAINING-{Guid.NewGuid():N}", "LL-REMAINING", "发布剩余长交期数量", "未指定", null,
            ReleaseScope.StandardLongLead, [publishedItem.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [publishedItem.Id] = 2 });
        Assert.Equal(2, Assert.Single(remaining.StandardBomSnapshot).Quantity);

        var second = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-NEW-{Guid.NewGuid():N}", "LL-NEW", "另一物料长交期发布", "未指定", null,
            ReleaseScope.StandardLongLead, [newItem.Id], "admin", UserRole.Administrator, default);
        Assert.Equal(new[] { newItem.Id }, second.SelectedBomItemIds);
    }

    [Fact]
    public async Task LongLeadStandardRelease_FormalPublicationBlocksCreateEditAndSubmit()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
            [new BomItemInput(1, "STD-LL-BLOCKED", "长交期件", 4, "个", null, "M1", "W1", true)],
            "admin", UserRole.Administrator, default);
        var item = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Standard, default));
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "RP-LL-BEFORE-FORMAL", "LL", "提前发布", "未指定", null,
            ReleaseScope.StandardLongLead, [item.Id], "admin", UserRole.Administrator, default);
        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, "RP-FORMAL-BLOCK", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "C:\\PDM\\Release\\standard") { Scope = ReleaseScope.StandardFormal }, default);
        var create = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, "RP-LL-AFTER-FORMAL", "LL", "提前发布", "未指定", null,
            ReleaseScope.StandardLongLead, [item.Id], "admin", UserRole.Administrator, default));
        var edit = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(
            draft.Id, "修改", [item.Id], new Dictionary<Guid, decimal> { [item.Id] = 1 }, "admin", UserRole.Administrator, default));
        var submit = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default));
        foreach (var error in new[] { create, edit, submit }) Assert.Contains("请使用增补/变更", error.Message);
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
    }

    [Fact]
    public async Task LongLeadStandardRelease_DraftCanUpdatePartialQuantityAndDeleteWithoutConflictingWithItself()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
        [
            new BomItemInput(1, "STD-LL-EDIT", "可编辑长交期件", 4, "个", null, "M1", "W1", true)
        ], "admin", UserRole.Administrator, default);
        var selectedItem = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Standard, default));

        var package = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, $"RP-LONGLEAD-EDIT-{Guid.NewGuid():N}", "LL-EDIT", "首次长交期数量", "未指定", null,
            ReleaseScope.StandardLongLead, [selectedItem.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [selectedItem.Id] = 3 });

        var updated = await workflow.UpdateReleasePackageDraftAsync(
            package.Id, "调整长交期数量", [selectedItem.Id],
            new Dictionary<Guid, decimal> { [selectedItem.Id] = 2 },
            "admin", UserRole.Administrator, default);

        Assert.Equal(package.Number, updated.Number);
        Assert.Equal(package.Scope, updated.Scope);
        Assert.Equal(package.WorkflowCode, updated.WorkflowCode);
        Assert.Equal(package.WorkflowVersion, updated.WorkflowVersion);
        Assert.Equal("调整长交期数量", updated.ChangeReason);
        Assert.Equal(2, Assert.Single(updated.StandardBomSnapshot).Quantity);
        Assert.Equal(2, publisher.PrepareCalls);

        await workflow.DeleteReleasePackageDraftAsync(package.Id, "admin", UserRole.Administrator, default);

        Assert.Null(await repository.FindReleasePackageAsync(package.Id, default));
        Assert.Equal(1, publisher.DiscardCalls);
    }

    [Fact]
    public async Task NonStandardRelease_AddsEarlyBomAndSupplementWithStandardRules()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await workflow.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
            [new BomItemInput(1, "NS-LL-001", "非标长交期件", 4, "个", "Q235B", "机架", "W1", true)],
            "admin", UserRole.Administrator, default);
        var item = Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default));
        var pending = new BomItem(Guid.NewGuid(), ProjectId, BomKind.Unclassified, 1, "NS-LL-PENDING", "待分类物料", 1, "个", null, null, "W1", false)
        {
            SourceDocumentId = Guid.NewGuid(),
            IsPendingClassification = true
        };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Unclassified, [pending], default);

        var draft = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "非标长交期", "未指定", null,
            ReleaseScope.NonStandardLongLead, [item.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [item.Id] = 2 });

        Assert.False(draft.LocksDocuments);
        Assert.False(draft.CreatesManufacturingBaseline);
        Assert.Null(draft.NonStandardBomVersionId);
        var releasedItem = Assert.Single(draft.NonStandardBomSnapshot);
        Assert.Equal(item.Id, releasedItem.Id);
        Assert.Equal(2, releasedItem.Quantity);
        Assert.Equal(pending.Id, Assert.Single(await repository.GetBomAsync(ProjectId, BomKind.Unclassified, default)).Id);
        await workflow.DeleteReleasePackageDraftAsync(draft.Id, "admin", UserRole.Administrator, default);

        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, "RP-NS-LL-PUBLISHED", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow.AddHours(-2), DateTimeOffset.UtcNow.AddHours(-2), "C:\\PDM\\Release\\nonstandard-long-lead")
        {
            Scope = ReleaseScope.NonStandardLongLead,
            SelectedBomItemIds = [item.Id],
            NonStandardBomSnapshot = [item with { Quantity = 2 }]
        }, default);
        var overRelease = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "超量", "未指定", null,
            ReleaseScope.NonStandardLongLead, [item.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [item.Id] = 3 }));
        Assert.Contains("超过剩余可发布数量2", overRelease.Message);

        await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, "RP-NS-FORMAL-PUBLISHED", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddHours(-1), "C:\\PDM\\Release\\nonstandard-formal")
        {
            Scope = ReleaseScope.NonStandardWithDrawing,
            NonStandardBomSnapshot = [item]
        }, default);
        var blockedLongLead = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "正式后提前发布", "未指定", null,
            ReleaseScope.NonStandardLongLead, [item.Id], "admin", UserRole.Administrator, default));
        Assert.Contains("请使用增补/变更", blockedLongLead.Message);

        var supplement = await workflow.CreateScopedReleasePackageAsync(
            ProjectId, null, string.Empty, string.Empty, "设计问题 / 设计变更", "未指定", null,
            ReleaseScope.NonStandardSupplement, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        Assert.Equal(ReleaseScope.NonStandardSupplement, supplement.Scope);
        Assert.StartsWith("ECN-", supplement.ChangeNumber);
        Assert.True(supplement.LocksDocuments);
        Assert.Equal(item.Id, Assert.Single(supplement.NonStandardBomSnapshot).Id);
        Assert.Equal(FormalSupplementPolicy.Default.MaximumCount, supplement.FormalSupplementMaximumCount);
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardLongLead, ReleaseScope.StandardFormal)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardLongLead, ReleaseScope.NonStandardWithDrawing)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalLongLead, ReleaseScope.ElectricalFormal)]
    public async Task EarlyBomRelease_AllowsProjectWithoutReferenceTreeAndBomOnlyFormalIsIndependent(
        BomKind kind,
        ReleaseScope earlyScope,
        ReleaseScope formalScope)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var project = await repository.CreateProjectAsync(
            new CreateProjectCommand($"EARLY-{Guid.NewGuid():N}", "无引用树前期发布", "admin", @"D:\PDM\Early", @"D:\Release\Early"),
            "admin",
            default);
        await repository.SetMainProjectStaffingAsync(
            project.Id, new SetMainProjectStaffingCommand("admin", [], ["admin"]), "admin", default);
        var item = Assert.Single(await workflow.ReplaceBomAsync(project.Id, kind,
            [new BomItemInput(1, $"{kind}-001", $"{kind}前期物料", 2, "个", kind == BomKind.NonStandard ? "Q235B" : null, "M1", "W1", true)],
            "admin", UserRole.Administrator, default));

        var early = await workflow.CreateScopedReleasePackageAsync(
            project.Id, null, string.Empty, string.Empty, "前期下发", "未指定", null,
            earlyScope, [item.Id], "admin", UserRole.Administrator, default,
            new Dictionary<Guid, decimal> { [item.Id] = 1 });

        Assert.Null(early.ReferenceSnapshotId);
        Assert.False(early.LocksDocuments);
        Assert.Equal(1, earlyScope switch
        {
            ReleaseScope.StandardLongLead => Assert.Single(early.StandardBomSnapshot).Quantity,
            ReleaseScope.NonStandardLongLead => Assert.Single(early.NonStandardBomSnapshot).Quantity,
            ReleaseScope.ElectricalLongLead => Assert.Single(early.ElectricalBomSnapshot).Quantity,
            _ => throw new InvalidOperationException()
        });

        if (kind != BomKind.NonStandard)
        {
            var formal = await workflow.CreateScopedReleasePackageAsync(project.Id, null, "", "", "正式发布", "未指定", null,
                formalScope, [item.Id], "admin", UserRole.Administrator, default);
            Assert.Null(formal.ReferenceSnapshotId);
            Assert.Equal(2, Assert.Single(kind == BomKind.Standard ? formal.StandardBomSnapshot : formal.ElectricalBomSnapshot).Quantity);
            return;
        }
        var formalError = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(
            project.Id, null, string.Empty, string.Empty, "正式发布", "未指定", null,
            formalScope, [], "admin", UserRole.Administrator, default));
        Assert.Contains("请选择本次发布的物料", formalError.Message);
    }

    [Fact]
    public async Task ReleasePackage_NonDraftCannotBeDeleted()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        var package = await repository.CreateReleasePackageAsync(new ReleasePackage(
            Guid.NewGuid(), ProjectId, $"RP-PUBLISHED-{Guid.NewGuid():N}", ReleasePackageState.Published, Guid.NewGuid(), "W1", "W1",
            [], DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow, "C:\\PDM\\Release\\published"), default);

        await Assert.ThrowsAsync<PdmConflictException>(() =>
            workflow.DeleteReleasePackageDraftAsync(package.Id, "admin", UserRole.Administrator, default));

        Assert.NotNull(await repository.FindReleasePackageAsync(package.Id, default));
        Assert.Equal(0, publisher.DiscardCalls);
    }

    [Theory]
    [InlineData(ReleaseScope.StandardFormal, BomKind.Standard, "standard-release", 2)]
    [InlineData(ReleaseScope.StandardLongLead, BomKind.Standard, "standard-release", 2)]
    [InlineData(ReleaseScope.NonStandardWithDrawing, BomKind.NonStandard, "nonstandard-release", 3)]
    [InlineData(ReleaseScope.NonStandardLongLead, BomKind.NonStandard, "nonstandard-release", 3)]
    [InlineData(ReleaseScope.ElectricalFormal, BomKind.Electrical, "electrical-release", 2)]
    [InlineData(ReleaseScope.ElectricalLongLead, BomKind.Electrical, "electrical-release", 2)]
    public async Task ScopedRelease_UsesIndependentBomWorkflowAndFreezesIt(ReleaseScope scope, BomKind kind, string code, int count)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        if (kind == BomKind.NonStandard)
            await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var settings = await repository.GetSystemSettingsAsync(default);
        var flows = settings.ApprovalWorkflows;
        settings = await workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = flows with
        {
            Standard = flows.Standard! with { Steps = [
                new(ApprovalStage.MechanicalEngineer, "标准件自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.MainDesigner, "标准件主设批准", ApprovalAssigneeSource.ProjectDesignLead)] },
            NonStandard = flows.NonStandard! with { Steps = [
                new(ApprovalStage.MechanicalEngineer, "非标件自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.MechanicalSupervisor, "非标件上级审核", ApprovalAssigneeSource.ParentUnitManager),
                new(ApprovalStage.MainDesigner, "非标件部门批准", ApprovalAssigneeSource.PrimaryUnitManager)] },
            Electrical = flows.Electrical with { Steps = [
                new(ApprovalStage.HardwareEngineer, "电气自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.StandardizationSupervisor, "电气终审", ApprovalAssigneeSource.FixedUser, "standardization-supervisor")] }
        } }, "admin", UserRole.Administrator, default);
        var template = settings.ApprovalWorkflows.ForBomKind(kind);
        var selectedIds = (await repository.GetBomAsync(ProjectId, kind, default)).Select(item => item.Id).ToArray();
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "", null,
            scope, selectedIds, "admin", UserRole.Administrator, default);
        Assert.Equal(code, package.WorkflowCode);
        Assert.Equal(template.Version, package.WorkflowVersion);
        Assert.Equal(count, package.ApprovalTasks.Count);
        Assert.Equal(template.Steps.Select(step => step.Name), package.ApprovalTasks.Select(task => task.StepName));
        if (kind == BomKind.NonStandard)
            Assert.Equal(new[] { "admin", "standardization-supervisor", "mechanical-supervisor" }, package.ApprovalTasks.Select(task => task.Assignee));
        else if (kind == BomKind.Electrical)
            Assert.Equal(new[] { "admin", "standardization-supervisor" }, package.ApprovalTasks.Select(task => task.Assignee));
        else
            Assert.All(package.ApprovalTasks, task => Assert.Equal("admin", task.Assignee));

        var changed = settings.ApprovalWorkflows.Standard! with { Steps = [
            new(ApprovalStage.MechanicalEngineer, "标准件自检", ApprovalAssigneeSource.Submitter),
            new(ApprovalStage.MechanicalSupervisor, "标准件上级批准", ApprovalAssigneeSource.ParentUnitManager)] };
        var updated = await workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with { Standard = changed } },
            "admin", UserRole.Administrator, default);
        Assert.Equal(settings.ApprovalWorkflows.Standard!.Version + 1, updated.ApprovalWorkflows.Standard!.Version);
        Assert.Equal(settings.ApprovalWorkflows.NonStandard!.Version, updated.ApprovalWorkflows.NonStandard!.Version);
        Assert.Equal(settings.ApprovalWorkflows.NonStandard.Steps, updated.ApprovalWorkflows.NonStandard.Steps);
        Assert.Equal(settings.ApprovalWorkflows.Electrical.Version, updated.ApprovalWorkflows.Electrical.Version);
        Assert.Equal(settings.ApprovalWorkflows.Electrical.Steps, updated.ApprovalWorkflows.Electrical.Steps);
        var submitted = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(package.WorkflowCode, submitted.WorkflowCode);
        Assert.Equal(package.WorkflowVersion, submitted.WorkflowVersion);
        Assert.Equal(package.ApprovalTasks.Select(task => task.Assignee), submitted.ApprovalTasks.Select(task => task.Assignee));
        Assert.Equal(count - 1, submitted.ApprovalTasks.Count(task => task.Decision is null));
    }

    [Fact]
    public async Task BomWorkflowSettings_RejectInvalidChainsAndPreserveNewTemplatesForOldClients()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var settings = await repository.GetSystemSettingsAsync(default);
        var template = settings.ApprovalWorkflows.Standard!;
        foreach (var steps in new ApprovalWorkflowStepTemplate[][] {
            [], [template.Steps[0]], [template.Steps[1], template.Steps[2]],
            [template.Steps[0], template.Steps[0]],
            [template.Steps[0], template.Steps[1] with { AssigneeSource = ApprovalAssigneeSource.FixedUser, FixedAssignee = " " }],
            [template.Steps[0], template.Steps[1] with { AssigneeSource = ApprovalAssigneeSource.FixedUnitManager }],
            [template.Steps[0], template.Steps[1] with { AssigneeSource = (ApprovalAssigneeSource)999 }],
            [template.Steps[0], template.Steps[1] with { Stage = (ApprovalStage)999 }],
            [template.Steps[0], template.Steps[1] with { Name = " " }]
        })
            await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(settings with {
                ApprovalWorkflows = settings.ApprovalWorkflows with { Standard = template with { Steps = steps } }
            }, "admin", UserRole.Administrator, default));
        var saved = await workflow.UpdateSystemSettingsAsync(settings, "admin", UserRole.Administrator, default);
        var legacy = saved.ApprovalWorkflows with { Standard = null, NonStandard = null };
        var restored = await workflow.UpdateSystemSettingsAsync(saved with { ApprovalWorkflows = legacy }, "admin", UserRole.Administrator, default);
        Assert.Equal(saved.ApprovalWorkflows.Standard!.Version, restored.ApprovalWorkflows.Standard!.Version);
        Assert.Equal(saved.ApprovalWorkflows.Standard.Steps, restored.ApprovalWorkflows.Standard.Steps);
        Assert.Equal(saved.ApprovalWorkflows.NonStandard!.Version, restored.ApprovalWorkflows.NonStandard!.Version);
        Assert.Equal(saved.ApprovalWorkflows.NonStandard.Steps, restored.ApprovalWorkflows.NonStandard.Steps);
    }

    [Theory]
    [InlineData(BomKind.Standard, ApprovalAssigneeSource.FixedUser)]
    [InlineData(BomKind.NonStandard, ApprovalAssigneeSource.FixedUser)]
    [InlineData(BomKind.Electrical, ApprovalAssigneeSource.FixedUser)]
    [InlineData(BomKind.Standard, ApprovalAssigneeSource.FixedUnitManager)]
    [InlineData(BomKind.NonStandard, ApprovalAssigneeSource.FixedUnitManager)]
    [InlineData(BomKind.Electrical, ApprovalAssigneeSource.FixedUnitManager)]
    public async Task BomWorkflow_FixedTargetsAreResolvedAndFrozen(BomKind kind, ApprovalAssigneeSource source)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        // 终审部门切换主负责人后，新负责人也必须属于本公司。
        if (kind == BomKind.Electrical && source == ApprovalAssigneeSource.FixedUnitManager)
            await PermissionTestUsers.Ensure(repository, ("mechanical-supervisor", UserRole.Approver));
        await ConfigureApprovalWorkflowsAsync(repository);
        if (kind == BomKind.Electrical && source == ApprovalAssigneeSource.FixedUnitManager)
        {
            await SetElectricalProjectCompanyAsync(repository);
            await PermissionTestUsers.Grant(repository, "Approver", ElectricalApprovalPermissions.Final);
        }
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        if (kind == BomKind.NonStandard) await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var fixedUnit = await repository.SaveOrganizationUnitAsync(new(null,
            Guid.Parse("70000000-0000-0000-0000-000000000001"), null, "FIXED-APPROVAL", "指定审批部门", OrganizationUnitKind.Department, true, 0), default);
        await repository.SetOrganizationUnitManagersAsync(fixedUnit.Id, "standardization-supervisor", [], default);
        var settings = await repository.GetSystemSettingsAsync(default);
        var flow = settings.ApprovalWorkflows.ForBomKind(kind);
        flow = flow with { Steps = [flow.Steps[0], new(flow.Steps[1].Stage, "指定审批", source,
            source == ApprovalAssigneeSource.FixedUser ? " mechanical-supervisor " : null,
            source == ApprovalAssigneeSource.FixedUnitManager ? fixedUnit.Id : null)] };
        var flows = kind switch {
            BomKind.Standard => settings.ApprovalWorkflows with { Standard = flow },
            BomKind.NonStandard => settings.ApprovalWorkflows with { NonStandard = flow },
            _ => settings.ApprovalWorkflows with { Electrical = flow }
        };
        var saved = await workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = flows }, "admin", UserRole.Administrator, default);
        Assert.Equal(source, (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ForBomKind(kind).Steps[1].AssigneeSource);
        // 指定部门不依赖提交人的主部门。
        await repository.SetOrganizationMembershipsAsync("admin", [], Guid.Empty, default);
        var scope = kind switch { BomKind.Standard => ReleaseScope.StandardFormal, BomKind.NonStandard => ReleaseScope.NonStandardWithDrawing, _ => ReleaseScope.ElectricalFormal };
        var package = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "", null, scope, CurrentIds(repository, kind), "admin", UserRole.Administrator, default);
        var expected = source == ApprovalAssigneeSource.FixedUser ? "mechanical-supervisor" : "standardization-supervisor";
        Assert.Equal(expected, package.ApprovalTasks[1].Assignee);
        await repository.SetOrganizationUnitManagersAsync(fixedUnit.Id, "mechanical-supervisor", [], default);
        Assert.Equal(expected, (await repository.FindReleasePackageAsync(package.Id, default))!.ApprovalTasks[1].Assignee);
        await workflow.DeleteReleasePackageDraftAsync(package.Id, "admin", UserRole.Administrator, default);
        if (source == ApprovalAssigneeSource.FixedUnitManager)
        {
            var next = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "", null, scope, CurrentIds(repository, kind), "admin", UserRole.Administrator, default);
            Assert.Equal("mechanical-supervisor", next.ApprovalTasks[1].Assignee);
            Assert.Equal(saved.ApprovalWorkflows.ForBomKind(kind).Version, next.WorkflowVersion);
        }
        else
        {
            await repository.UpdateUserAsync("mechanical-supervisor", "机械主管", UserRole.Approver, "Approver", ["Approver"], false, default);
            var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "", null,
                scope, CurrentIds(repository, kind), "admin", UserRole.Administrator, default));
            Assert.Contains("已停用", error.Message);
        }
    }

    [Fact]
    public async Task BomWorkflowSettings_RejectUnavailableFixedTargets()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var settings = await repository.GetSystemSettingsAsync(default);
        var unit = await repository.SaveOrganizationUnitAsync(new(null, Guid.Parse("70000000-0000-0000-0000-000000000001"), null,
            "NO-MANAGER", "未设置负责人部门", OrganizationUnitKind.Department, true, 0), default);
        var template = settings.ApprovalWorkflows.Standard!;
        foreach (var invalid in new ApprovalWorkflowStepTemplate[] {
            new(ApprovalStage.MainDesigner, "指定人员", ApprovalAssigneeSource.FixedUser, "missing-user"),
            new(ApprovalStage.MainDesigner, "指定部门", ApprovalAssigneeSource.FixedUnitManager, FixedUnitId: Guid.NewGuid()),
            new(ApprovalStage.MainDesigner, "指定部门", ApprovalAssigneeSource.FixedUnitManager, FixedUnitId: unit.Id)
        })
            await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with {
                Standard = template with { Steps = [template.Steps[0], invalid] }
            } }, "admin", UserRole.Administrator, default));
        await repository.UpdateUserAsync("mechanical-supervisor", "机械主管", UserRole.Approver, "Approver", ["Approver"], false, default);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with {
            Standard = template with { Steps = [template.Steps[0], new(ApprovalStage.MainDesigner, "停用人员", ApprovalAssigneeSource.FixedUser, "mechanical-supervisor")] }
        } }, "admin", UserRole.Administrator, default));
    }

    private static async Task SetElectricalProjectCompanyAsync(InMemoryPdmRepository repository)
    {
        // The historical seed predates company ownership. Assigned electrical approval requires a company.
        var seededProjects = (ConcurrentDictionary<Guid, Project>)typeof(InMemoryPdmRepository)
            .GetField("projects", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(repository)!;
        var approver = await repository.FindUserAsync("standardization-supervisor", default);
        seededProjects[ProjectId] = seededProjects[ProjectId] with { OrganizationId = approver!.CompanyId };
    }

    private static async Task ConfigureApprovalWorkflowsAsync(InMemoryPdmRepository repository, string designLead = "admin")
    {
        if (await repository.FindUserAsync("admin", default) is null)
            await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        if (await repository.FindUserAsync("mechanical-supervisor", default) is null)
            await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "mechanical-supervisor", "机械主管", "unused", UserRole.Approver, true), default);
        if (await repository.FindUserAsync("standardization-supervisor", default) is null)
            await PermissionTestUsers.Ensure(repository, ("standardization-supervisor", UserRole.Approver));

        var organizationId = Guid.Parse("70000000-0000-0000-0000-000000000001");
        var division = await repository.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, null, "APPROVAL-DIV", "审批测试事业部", OrganizationUnitKind.BusinessDivision, true, 0), default);
        var department = await repository.SaveOrganizationUnitAsync(
            new SaveOrganizationUnitCommand(null, organizationId, division.Id, "APPROVAL-DEPT", "审批测试部门", OrganizationUnitKind.Department, true, 0), default);
        await repository.SetOrganizationMembershipsAsync("admin", [department.Id], department.Id, default);
        await repository.SetOrganizationUnitManagersAsync(department.Id, "mechanical-supervisor", [], default);
        await repository.SetOrganizationUnitManagersAsync(division.Id, "standardization-supervisor", [], default);
        var settings = await repository.GetSystemSettingsAsync(default);
        await repository.UpdateSystemSettingsAsync(settings with
        {
            ApprovalWorkflows = settings.ApprovalWorkflows with
            {
                Electrical = settings.ApprovalWorkflows.Electrical with
                {
                    Steps = [settings.ApprovalWorkflows.Electrical.Steps[0],
                        new(ApprovalStage.StandardizationSupervisor, "标准化主管终审", ApprovalAssigneeSource.FixedUser, "standardization-supervisor")]
                }
            }
        }, default);
        await repository.SetMainProjectStaffingAsync(ProjectId, new SetMainProjectStaffingCommand("admin", [], [designLead]), "admin", default);
    }

    private static Task ConfigureU9ReadOnlyAsync(InMemoryMaterialRepository materials, TimeProvider time) =>
        materials.SaveIntegrationConfigurationAsync(new(
            "http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "admin", time.GetUtcNow(),
            UnitCodeMappings: new Dictionary<string, string>()), default);

    private static async Task PrepareApprovedNonStandardDrawingReviewAsync(InMemoryPdmRepository repository, PdmWorkflowService workflow, bool completePropertyWriteback = true,
        IReadOnlyList<DocumentReferenceNode>? modelChildren = null, bool independentReview = true)
    {
        await PermissionTestUsers.Ensure(repository, ("submitter", UserRole.Administrator), ("designer", UserRole.Administrator), ("drawing-reviewer", UserRole.Administrator), ("cad-client", UserRole.Administrator));
        foreach (var held in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(held.Id, "admin", "隔离测试准备", default);
        if (await repository.FindUserAsync("mechanical-supervisor", default) is null)
            await repository.CreateUserAsync(new UserAccount(Guid.NewGuid(), "mechanical-supervisor", "机械主管", "unused", UserRole.Approver, true), default);
        var reviewDepartment = (await repository.GetOrganizationDirectoryAsync(default)).Units.FirstOrDefault(unit => unit.Code == "APPROVAL-DEPT")
            ?? await repository.SaveOrganizationUnitAsync(
                new SaveOrganizationUnitCommand(null, Guid.Parse("70000000-0000-0000-0000-000000000001"), null, "APPROVAL-DEPT", "审批测试部门", OrganizationUnitKind.Department, true, 0), default);
        await repository.SetOrganizationMembershipsAsync("submitter", [reviewDepartment.Id], reviewDepartment.Id, default);
        await repository.SetOrganizationUnitManagersAsync(reviewDepartment.Id, "mechanical-supervisor", [], default);
        var documents = await repository.ListDocumentsAsync(ProjectId, default);
        var model = documents.Single(document => document.DrawingNumber == "A01-100" && document.Kind == DocumentKind.Assembly);
        var drawing = documents.Single(document => document.DrawingNumber == "A01-100" && document.Kind == DocumentKind.Drawing);
        await CheckInAsync(repository, model.Id, "designer", new Dictionary<string, string?> { ["物料分类"] = "非标件" }, 'A', children: modelChildren);
        var frozenModel = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        await CheckInAsync(repository, drawing.Id, "designer", new Dictionary<string, string?>(), 'B', children: [frozenModel.ReferenceSnapshot with { Revision = frozenModel.Revision }]);
        // The fixture's design tree must pin the version actually archived above,
        // just as a real complete assembly archive does (the seed tree predates versions).
        var currentSnapshot = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        var modelVersion = (await repository.ListDocumentVersionsAsync(model.Id, default)).First();
        DocumentReferenceNode PinModel(DocumentReferenceNode node) => node with
        {
            Revision = node.DocumentId == model.Id ? modelVersion.Revision : node.Revision,
            Children = node.Children.Select(PinModel).ToArray()
        };
        await CheckInAsync(repository, currentSnapshot.RootDocumentId, "designer", new Dictionary<string, string?> { ["物料分类"] = "部件图" }, 'F',
            isProjectRoot: true, children: currentSnapshot.Root.Children.Select(PinModel).ToArray());
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard,
        [
            new BomItem(Guid.NewGuid(), ProjectId, BomKind.NonStandard, 1, "A01-100", "机架组件", 1, "件", "Q235B", null, "W1", true)
            {
                SourceDocumentId = model.Id,
                SourceConfiguration = "默认",
                Source = "Auto"
            }
        ], default);

        if (!independentReview) return;
        var review = await workflow.CreateDrawingReviewPackageAsync(ProjectId, "submitter", UserRole.Administrator, default);
        var item = Assert.Single(review.Items);
        review = await workflow.DecideDrawingReviewTargetAsync(review.Id, item.Id,
            new DecideDrawingReviewTargetCommand(DrawingReviewTarget.Drawing2D, DrawingReviewDecision.Approve, "2D通过"),
            "drawing-reviewer", UserRole.Administrator, default);
        review = await workflow.DecideDrawingReviewSupervisorAsync(review.Id,
            new DecideDrawingReviewSupervisorCommand(DrawingReviewDecision.Approve, "机械主管批准"),
            "mechanical-supervisor", UserRole.Administrator, default);

        if (!completePropertyWriteback)
        {
            // 主管批准后进入属性写回阶段；写回由CAD客户端异步完成，此时审核结论已经成立。
            Assert.Equal(DrawingReviewPackageState.WritingProperties,
                (await repository.FindDrawingReviewPackageAsync(review.Id, default))?.State);
            return;
        }

        var request = Assert.Single(await repository.ListCadPropertyWritebacksAsync(ProjectId, default));
        Assert.Equal(drawing.Id, request.SourceDocumentId);
        await workflow.StartCadPropertyWritebackAsync(request.Id, "cad-client", UserRole.Administrator, default);
        var result = await CheckInAsync(repository, request.SourceDocumentId, "cad-client", request.Properties, 'D', request.Id,
            children: [frozenModel.ReferenceSnapshot with { Revision = frozenModel.Revision }]);
        await workflow.CompleteCadPropertyWritebackAsync(request.Id, Assert.IsType<DocumentVersion>(result.Version).Id,
            "cad-client", UserRole.Administrator, default);

        Assert.Equal(DrawingReviewPackageState.Approved,
            (await repository.FindDrawingReviewPackageAsync(review.Id, default))?.State);
    }

    private static async Task<DocumentCheckInResult> CheckInAsync(
        InMemoryPdmRepository repository,
        Guid documentId,
        string actor,
        IReadOnlyDictionary<string, string?> properties,
        char hashCharacter,
        Guid? drawingReviewWritebackId = null,
        bool isProjectRoot = false,
        IReadOnlyList<DocumentReferenceNode>? children = null)
    {
        var sessionId = Guid.NewGuid();
        var document = await repository.CheckoutAsync(documentId, actor, sessionId, "TEST-WS",
            DateTimeOffset.UtcNow.AddMinutes(15), drawingReviewWritebackId, default);
        var root = new DocumentReferenceNode(Guid.NewGuid(), document.Id, document.DrawingNumber, document.FileName, document.Name,
            document.Kind, "默认", 1, ReferenceNodeStatus.Normal, document.Revision, actor, children ?? []);
        return await repository.CheckInVersionAsync(documentId, actor, sessionId, new DocumentVersionCommit(
            new StoredFile($"versions/{document.FileName}", 128, new string(hashCharacter, 64), DateTimeOffset.UtcNow),
            "测试存档",
            properties,
            new CadReferenceSnapshot(Guid.NewGuid(), ProjectId, document.Id, DateTimeOffset.UtcNow, actor, root, new string('F', 64)),
            [],
            [], IsProjectRoot: isProjectRoot), drawingReviewWritebackId, default);
    }

    private static Dictionary<string, string?> StandardMaterialProperties(string code, string model, string brand) => new()
    {
        [CadPropertyCardSnapshot.ScopePrefix + "物料分类"] = "Global",
        [CadPropertyCardSnapshot.ScopePrefix + "物料编码"] = "Global",
        [CadPropertyCardSnapshot.ScopePrefix + "型号"] = "Global",
        [CadPropertyCardSnapshot.ScopePrefix + "品牌"] = "Global",
        ["全局/物料分类"] = "标准件",
        ["全局/物料编码"] = code,
        ["全局/型号"] = model,
        ["全局/品牌"] = brand
    };

    private static async Task AddApprovedStandardMaterialAsync(
        InMemoryMaterialRepository repository,
        string code,
        string model,
        string brand)
    {
        var category = await repository.FindCategoryAsync("0102", default) ?? throw new InvalidOperationException();
        var now = DateTimeOffset.UtcNow;
        await repository.CreateMaterialAsync(new PdmMaterial(
            Guid.NewGuid(), code, $"料品{code}", MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
            model, null, null, brand, null, null, null, null,
            MaterialApprovalStatus.Approved, "admin", now, "0102", null, code, MaterialSyncStatus.Succeeded,
            "admin", now, "admin", now, 1, "0102", U9SyncConfirmed: true), category, default);
    }

    private static async Task<ReleasePackage> PublishAsync(PdmWorkflowService workflow, ReleasePackage package)
    {
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        package = await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.ProcessReview).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "工艺审核通过", default);
        return await workflow.DecideAsync(package.ApprovalTasks.Single(task => task.Stage == ApprovalStage.Approval).Id,
            "admin", UserRole.Administrator, ApprovalDecision.Approved, "批准发布", default);
    }

    /// <summary>测试用转图器：为传入的图档生成预览，并记录是否要求保留已有预览。</summary>
    private static DocumentPreviewArtifact MaterializePreview(Project project, DocumentPreviewArtifact preview)
    {
        var path = Path.Combine(project.VaultLocation, preview.StorageRelativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = System.Text.Encoding.UTF8.GetBytes("verified-preview");
        File.WriteAllBytes(path, bytes);
        return preview with { FileLength = bytes.Length, Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)) };
    }

    private sealed class RecordingPreviewConverter(TimeProvider timeProvider) : IServerPreviewConverter
    {
        public Guid? FailDocumentId { get; set; }
        public bool LastKeepExistingPreviews { get; private set; }
        public IReadOnlyList<Guid> LastDocumentIds { get; private set; } = [];

        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
            ReleasePackage package,
            Project project,
            IReadOnlyList<ReleasePreviewSource> sources,
            string stagingDirectory,
            CancellationToken cancellationToken) =>
            GenerateAsync(package, project, sources, stagingDirectory, cancellationToken, false);

        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
            ReleasePackage package,
            Project project,
            IReadOnlyList<ReleasePreviewSource> sources,
            string stagingDirectory,
            CancellationToken cancellationToken,
            bool keepExistingPreviews)
        {
            LastKeepExistingPreviews = keepExistingPreviews;
            LastDocumentIds = sources.Select(source => source.DocumentId).ToArray();
            var convertedAt = timeProvider.GetUtcNow();
            IReadOnlyDictionary<Guid, DocumentPreviewArtifact> artifacts = sources.Where(source => source.DocumentId != FailDocumentId).ToDictionary(
                source => source.DocumentId,
                source => new DocumentPreviewArtifact(
                    source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step,
                    Path.Combine(".release-previews", package.Id.ToString("N"), $"{source.DocumentId:N}{(source.Kind == DocumentKind.Drawing ? ".pdf" : ".step")}"),
                    16,
                    new string('C', 64),
                    source.Kind == DocumentKind.Drawing ? new string('F', 64) : source.SourceSha256));
            artifacts = artifacts.ToDictionary(pair => pair.Key, pair => MaterializePreview(project, pair.Value));
            _ = stagingDirectory;
            _ = convertedAt;
            if (sources.FirstOrDefault(source => source.DocumentId == FailDocumentId) is { } failed)
                throw new PartialPreviewConversionException(artifacts, new Dictionary<Guid, string> { [failed.DocumentId] = "自动恢复后仍失败，请检查嵌入对象。" },
                    failed.FileName + "：自动恢复后仍失败，请检查嵌入对象。");
            return Task.FromResult(artifacts);
        }
    }

    [Fact]
    public async Task ProductionDrawings_ListOnlyReleasedCurrentAndKeepDeliverySeparateFromVersion()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-PRODUCTION-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        await PublishAsync(workflow, package);

        var service = new ProductionDrawingService(repository);
        var before = await service.ListAsync("admin", UserRole.Administrator, false, ProjectId, default);
        var drawing = Assert.Single(before, item => item.DrawingNumber == "A01-100");
        Assert.True(drawing.IsCurrent);
        Assert.Equal("admin", drawing.PublishedBy);
        Assert.False(drawing.LegacyUnverified);
        var modelFile = Assert.Single(drawing.ModelFiles);
        Assert.False(modelFile.StepReady);
        Assert.NotNull(modelFile.VersionId);
        var modelVersion = await repository.FindDocumentVersionAsync(modelFile.DocumentId, modelFile.VersionId!.Value, default);
        Assert.Equal(drawing.ReleasePackageId, modelVersion!.ReleasePackageId);
        Assert.Null(modelVersion.Preview);
        var publishedPackage = await repository.FindReleasePackageAsync(drawing.ReleasePackageId, default);
        Assert.NotNull(publishedPackage);
        Assert.NotEmpty(drawing.BomItems);
        Assert.All(drawing.BomItems, item => Assert.Contains(item, publishedPackage.NonStandardBomSnapshot));
        var version = await repository.FindDocumentVersionAsync(drawing.DocumentId, drawing.VersionId, default);
        Assert.NotNull(version);
        Assert.NotEqual(version.SourceVersionId, version.Id);

        await CheckInAsync(repository, drawing.DocumentId, "designer", new Dictionary<string, string?>(), '9');
        var afterWork = Assert.Single(await service.ListAsync("admin", UserRole.Administrator, false, ProjectId, default),
            item => item.DocumentId == drawing.DocumentId);
        Assert.Equal(drawing.VersionId, afterWork.VersionId);

        await service.UpdateDeliveryAsync(drawing.ReleasePackageId, drawing.DocumentId,
            new DrawingDeliveryOverride("Urgent", new DateOnly(2026, 10, 1)), "admin", UserRole.Administrator, default);
        var after = Assert.Single(await service.ListAsync("admin", UserRole.Administrator, false, ProjectId, default),
            item => item.DocumentId == drawing.DocumentId);
        Assert.Equal(drawing.VersionId, after.VersionId);
        Assert.Equal("Urgent", after.Priority);
        Assert.Equal(new DateOnly(2026, 10, 1), after.RequiredOn);
        Assert.Contains(await repository.ListAuditAsync("admin", UserRole.Administrator, 50, default),
            entry => entry.Action == "production-drawing.delivery.update" && entry.EntityId == drawing.DocumentId.ToString());
    }

    [Fact]
    public async Task ProductionDrawings_MarksModelStepPendingWhenThePackageHasNoStepPreview()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(),
            new RecordingPublisher { PreviewOnlyDrawings = true }, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-PRODUCTION-STEP-PENDING-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        await PublishAsync(workflow, package);

        var drawing = Assert.Single(await new ProductionDrawingService(repository)
            .ListAsync("admin", UserRole.Administrator, false, ProjectId, default), item => item.DrawingNumber == "A01-100");
        var modelFile = Assert.Single(drawing.ModelFiles);
        Assert.NotNull(modelFile.VersionId);
        Assert.False(modelFile.StepReady);
        Assert.True(drawing.PdfReady);
    }

    [Fact]
    public async Task DrawingPublication_ConversionFailureWaitsAndCanResumeWithoutReapproval()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher { ConversionUnavailable = true };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-CONVERSION-WAIT-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        await PublishAsync(workflow, package);
        var waiting = (await repository.FindReleasePackageAsync(package.Id, default))!;
        Assert.Equal(ReleasePackageState.Publishing, waiting.State);
        Assert.Equal(ReleasePreviewState.Pending, waiting.PreviewState);
        Assert.Contains("超时", waiting.PreviewError);
        Assert.All(waiting.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
        Assert.DoesNotContain(await repository.ListProjectDocumentVersionsAsync(ProjectId, default), version => version.ReleasePackageId == package.Id);
        await workflow.DemandReleasePreviewRetryAsync(package.Id, "admin", UserRole.Administrator, default);
        publisher.ConversionUnavailable = false;
        var published = await workflow.ResumePublishAsync(package.Id, default);
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.All(published.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
    }

    [Theory]
    [InlineData(ReleaseScope.NonStandardWithDrawing)]
    [InlineData(ReleaseScope.NonStandardLongLead)]
    public async Task DrawingPublication_TerminalFailureCanResumeFromFrozenApproval(ReleaseScope scope)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher { ConversionUnavailable = true };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var seededPackage = Assert.Single(await repository.ListReleasePackagesAsync(ProjectId, default));
        await repository.MarkPublishFailedAsync(seededPackage.Id, "清理测试初始审批", default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            scope, CurrentIds(repository, BomKind.NonStandard), "admin", UserRole.Administrator, default);
        var approved = await PublishThroughAllStepsAsync(workflow, draft, repository);
        Assert.Equal(ReleasePackageState.Publishing, approved.State);
        await repository.MarkPublishFailedAsync(approved.Id, "转图任务意外终止", default);
        var failed = (await repository.FindReleasePackageAsync(approved.Id, default))!;
        Assert.True(failed.CanResumePreviewRetry);
        Assert.False((failed with { ApprovalTasks = [] }).CanResumePreviewRetry);
        Assert.False((failed with { VersionBindings = [] }).CanResumePreviewRetry);

        var competing = failed with { Id = Guid.NewGuid(), Scope = ReleaseScope.NonStandardWithDrawing, State = ReleasePackageState.Publishing };
        await repository.CreateReleasePackageAsync(competing, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DemandReleasePreviewRetryAsync(failed.Id, "admin", UserRole.Administrator, default));
        Assert.Equal(ReleasePackageState.PublishFailed, (await repository.FindReleasePackageAsync(failed.Id, default))!.State);
        await repository.MarkPublishFailedAsync(competing.Id, "测试结束", default);

        if (failed.NonStandardBomVersionId is Guid bomId)
        {
            await repository.SetBomVersionStateAsync([bomId], BomVersionState.Draft, "admin", null, default);
            await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DemandReleasePreviewRetryAsync(failed.Id, "admin", UserRole.Administrator, default));
            await repository.SetBomVersionStateAsync([bomId], BomVersionState.InReview, "admin", null, default);
        }
        var workingBom = await repository.GetBomAsync(ProjectId, BomKind.NonStandard, default);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, workingBom.Select(item => item with { Quantity = item.Quantity + 1 }).ToArray(), default);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DemandReleasePreviewRetryAsync(failed.Id, "admin", UserRole.Administrator, default));
        Assert.Equal(ReleasePackageState.PublishFailed, (await repository.FindReleasePackageAsync(failed.Id, default))!.State);
        await repository.ReplaceBomAsync(ProjectId, BomKind.NonStandard, workingBom, default);

        var requeued = await workflow.DemandReleasePreviewRetryAsync(failed.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(ReleasePackageState.Publishing, requeued.State);
        Assert.Equal(ReleasePreviewState.Pending, requeued.PreviewState);
        Assert.Equal(0, requeued.PreviewAttempts);
        Assert.Null(requeued.PublishError);
        Assert.Equal(failed.ApprovalTasks.ToArray(), requeued.ApprovalTasks.ToArray());
        Assert.Equal(failed.NonStandardBomSnapshot.ToArray(), requeued.NonStandardBomSnapshot.ToArray());
        await Assert.ThrowsAsync<PdmConflictException>(() => repository.ResumeFailedReleasePreviewAsync(failed, DateTimeOffset.UtcNow, default));

        publisher.ConversionUnavailable = false;
        var published = await workflow.ResumePublishAsync(requeued.Id, default);
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.Equal(failed.ApprovalTasks.ToArray(), published.ApprovalTasks.ToArray());
        Assert.Equal(failed.NonStandardBomSnapshot.ToArray(), published.NonStandardBomSnapshot.ToArray());
    }

    [Fact]
    public async Task DrawingPublication_StopsAutomaticRetriesAndPreservesApprovalUntilExplicitRetry()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var publisher = new RecordingPublisher { ConversionUnavailable = true };
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(ProjectId, null, $"RP-CONVERSION-STOP-{Guid.NewGuid():N}",
            "admin", "admin", "admin", UserRole.Administrator, default);
        await PublishAsync(workflow, package);
        for (var attempt = 1; attempt < ReleasePreviewService.MaxAttempts; attempt++)
            await workflow.ResumePublishAsync(package.Id, default);
        var paused = (await repository.FindReleasePackageAsync(package.Id, default))!;
        Assert.Equal(ReleasePackageState.Publishing, paused.State);
        Assert.Equal(ReleasePreviewState.Failed, paused.PreviewState);
        Assert.Equal(ReleasePreviewService.MaxAttempts, paused.PreviewAttempts);
        Assert.Contains("超时", paused.PreviewError);
        Assert.All(paused.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
        Assert.DoesNotContain(package.Id, await repository.ListPublishingReleasePackageIdsAsync(20, default));
        await workflow.ResumePublishAsync(package.Id, default);
        Assert.Equal(ReleasePreviewService.MaxAttempts, publisher.PublishCalls);
        // 旧数据即使已重试41次，也不能再启动一次转换。
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Running, "旧转图错误", 41, DateTimeOffset.UtcNow, default);
        var legacy = await workflow.ResumePublishAsync(package.Id, default);
        Assert.Equal(ReleasePreviewState.Failed, legacy.PreviewState);
        Assert.Equal(41, legacy.PreviewAttempts);
        Assert.Equal(ReleasePreviewService.MaxAttempts, publisher.PublishCalls);
        publisher.ConversionUnavailable = false;
        var requeued = await workflow.DemandReleasePreviewRetryAsync(package.Id, "admin", UserRole.Administrator, default);
        Assert.Equal(0, requeued.PreviewAttempts);
        Assert.Contains(package.Id, await repository.ListPublishingReleasePackageIdsAsync(20, default));
        var published = await workflow.ResumePublishAsync(package.Id, default);
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.All(published.ApprovalTasks, task => Assert.Equal(ApprovalDecision.Approved, task.Decision));
    }

    [Fact]
    public async Task DrawingPublication_StopsWithoutAFormalSourceAndDoesNotCreatePartialVersions()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(),
            new RecordingPublisher { OmitFormalDrawings = true }, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-SOURCE-FAIL-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => PublishAsync(workflow, package));
        var failed = await repository.FindReleasePackageAsync(package.Id, default);
        Assert.Equal(ReleasePackageState.PublishFailed, failed!.State);
        Assert.DoesNotContain(await repository.ListProjectDocumentVersionsAsync(ProjectId, default),
            version => version.ReleasePackageId == package.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPublicationCanReturnToDraftOnlyBeforeFormalVersionsExist(bool hasFormalVersions)
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(),
            new RecordingPublisher { OmitFormalDrawings = true }, TimeProvider.System);
        foreach (var document in await repository.ListCheckedOutDocumentsAsync(default))
            await repository.ForceReleaseCheckoutAsync(document.Id, "admin", "测试准备", default);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var package = await workflow.CreateReleasePackageAsync(
            ProjectId, null, $"RP-FAILED-RETURN-{Guid.NewGuid():N}", "admin", "admin", "admin", UserRole.Administrator, default);
        await Assert.ThrowsAsync<PdmConflictException>(() => PublishAsync(workflow, package));
        var failed = (await repository.FindReleasePackageAsync(package.Id, default))!;
        Assert.Equal(ReleasePackageState.PublishFailed, failed.State);
        if (hasFormalVersions)
        {
            var version = (await repository.ListProjectDocumentVersionsAsync(ProjectId, default)).First();
            var versions = (IDictionary<Guid, DocumentVersion>)typeof(InMemoryPdmRepository)
                .GetField("versions", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(repository)!;
            var released = version with { Id = Guid.NewGuid(), Status = DocumentVersionStatus.Released, ReleasePackageId = package.Id };
            versions.Add(released.Id, released);
            await Assert.ThrowsAsync<PdmConflictException>(() => workflow.WithdrawReleasePackageAsync(
                failed.Id, "admin", UserRole.Administrator, "退回核对", default));
            Assert.Equal(ReleasePackageState.PublishFailed, (await repository.FindReleasePackageAsync(package.Id, default))!.State);
            return;
        }
        await repository.MarkReleasePreviewStateAsync(package.Id, ReleasePreviewState.Failed, "旧转换错误", 2, DateTimeOffset.UtcNow, default);
        var draft = await workflow.WithdrawReleasePackageAsync(failed.Id, "admin", UserRole.Administrator, "退回修改发布范围", default);
        Assert.Equal(ReleasePackageState.Draft, draft.State);
        Assert.All(draft.ApprovalTasks, task => Assert.Null(task.Decision));
        Assert.Null(draft.PublishError);
        Assert.Equal(ReleasePreviewState.None, draft.PreviewState);
        Assert.Null(draft.PreviewError);
        Assert.Equal(0, draft.PreviewAttempts);
        Assert.DoesNotContain(await repository.ListBomVersionsAsync(ProjectId, null, default), version => version.State == BomVersionState.InReview);
        var audit = Assert.Single(await repository.ListProjectAuditAsync(ProjectId, 100, default),
            item => item.Action == "release-package.withdraw" && item.EntityId == failed.Id.ToString());
        Assert.Contains(System.Text.Json.JsonSerializer.Serialize(failed.PublishError), audit.Detail);
        Assert.Contains(failed.ApprovalTasks.Last().Id.ToString(), audit.Detail);
        Assert.Equal(ReleasePackageState.ProcessReview,
            (await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default)).State);
    }

    /// <summary>模拟被服务重启打断的转图：转换过程中抛出取消异常。</summary>
    private sealed class CanceledPreviewConverter : IServerPreviewConverter
    {
        public Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
            ReleasePackage package,
            Project project,
            IReadOnlyList<ReleasePreviewSource> sources,
            string stagingDirectory,
            CancellationToken cancellationToken) =>
            throw new OperationCanceledException("发布转图任务随应用停止而中断。");
    }

    private sealed class RecordingPublisher : IReleasePackagePublisher
    {
        public int PrepareCalls { get; private set; }
        public int DiscardCalls { get; private set; }
        public int ValidateCalls { get; private set; }
        public int PublishCalls { get; private set; }
        public IReadOnlyList<ReleasePreviewSource> PreviewSources { get; private set; } = [];
        /// <summary>模拟转图失败：发布照常完成，转图转为后台单独事项。</summary>
        public string? PreviewError { get; init; }
        public string PublishedPath { get; init; } = "C:\\PDM\\Release\\package";
        /// <summary>模拟只有工程图转成功、模型转失败：预览只返回工程图。</summary>
        public bool PreviewOnlyDrawings { get; init; }
        public bool OmitFormalDrawings { get; init; }
        public bool ConversionUnavailable { get; set; }
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) { PrepareCalls++; return Task.CompletedTask; }
        public Task DiscardDraftAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) { DiscardCalls++; return Task.CompletedTask; }
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) { ValidateCalls++; return Task.CompletedTask; }
        public Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources, CancellationToken cancellationToken)
        {
            PublishCalls++;
            if (ConversionUnavailable) throw new ReleaseConversionPendingException("转图服务器连接超时", new TimeoutException());
            PreviewSources = sources.ToArray();
            var previews = sources.ToDictionary(
                source => source.DocumentId,
                source => new DocumentPreviewArtifact(
                    source.Kind == DocumentKind.Drawing ? DocumentPreviewFormat.Pdf : DocumentPreviewFormat.Step,
                    $".release-previews/{source.DocumentId:N}.{(source.Kind == DocumentKind.Drawing ? "pdf" : "step")}",
                    1,
                    new string('A', 64),
                    source.Kind == DocumentKind.Drawing && !ReleasePreviewPolicy.DeliversFrozenDrawings(package) ? new string('F', 64) : source.SourceSha256));
            if (PreviewOnlyDrawings) previews = previews.Where(pair => sources.Single(source => source.DocumentId == pair.Key).Kind == DocumentKind.Drawing).ToDictionary(pair => pair.Key, pair => pair.Value);
            var published = PreviewError is null || PreviewOnlyDrawings ? previews : new Dictionary<Guid, DocumentPreviewArtifact>();
            var publishedPath = PublishedPath;
            if (project.VaultLocation.Contains("pdm-release-preview-test", StringComparison.OrdinalIgnoreCase))
            {
                publishedPath = Path.Combine(project.ReleaseLocation, package.Number);
                Directory.CreateDirectory(publishedPath);
                published = published.ToDictionary(pair => pair.Key, pair => MaterializePreview(project, pair.Value));
                foreach (var preview in published.Values)
                {
                    var target = ReleaseDeliveryFiles.PreviewPath(publishedPath, preview);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Copy(Path.Combine(project.VaultLocation, preview.StorageRelativePath), target, true);
                }
            }
            var formal = sources.Where(source => source.Kind == DocumentKind.Drawing).ToDictionary(
                source => source.DocumentId,
                source => new FormalDrawingSource(source.SourceVersionId,
                    $".release-formal/{package.Id:N}/{source.DocumentId:N}.slddrw",
                    source.FileLength, new string('F', 64), source.ExpectedFormalRevision,
                    $"UPLM-DRAWING|{source.DrawingNumber}|{source.ExpectedFormalRevision}|{source.DocumentId:N}"));
            return Task.FromResult(new ReleasePublication(publishedPath, published, PreviewError,
                OmitFormalDrawings ? new Dictionary<Guid, FormalDrawingSource>() : formal));
        }
    }

    private static async Task<ReleasePackage> PublishThroughAllStepsAsync(PdmWorkflowService workflow, ReleasePackage package, InMemoryPdmRepository? repository = null)
    {
        package = await workflow.SubmitReleasePackageAsync(package.Id, "admin", UserRole.Administrator, default);
        foreach (var task in package.ApprovalTasks.Where(task => task.Decision is null).OrderBy(task => task.StepOrder))
        {
            if (repository is not null) await ConfirmMergedDrawingsAsync(repository, package);
            package = await workflow.DecideAsync(task.Id, task.Assignee, UserRole.Approver, ApprovalDecision.Approved, "同意", default);
        }
        return package;
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class MutableTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now = now.Add(duration);
    }

    private sealed class UnusedFileStorage : IFileStorage
    {
        public Task<StoredFile> CompleteUploadAsync(Guid sessionId, string relativeTargetPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<StoredFile> CopyVersionAsync(Project project, StoredFile source, string relativeTargetPath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UploadSession> GetUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> IsAvailableAsync(string location, CancellationToken cancellationToken) => Task.FromResult(true);
        public Task<Stream> OpenReadAsync(string absolutePath, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UploadSession> StartUploadAsync(Guid projectId, string fileName, long totalLength, string expectedSha256, CancellationToken cancellationToken, string? owner = null) => throw new NotSupportedException();
        public Task VerifyStoredFileAsync(Project project, StoredFile file, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<UploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    private sealed class TestU9SecretProtector : IU9SecretProtector
    {
        public string Protect(string secret) => $"protected:{secret}";
        public string Unprotect(string ciphertext) => ciphertext[10..];
    }

    private sealed class ReadOnlyU9OpenApiClient : IU9OpenApiClient
    {
        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new U9AuthenticationResult("token"));
        public Task<U9ItemQueryResult> QueryItemsAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("自动创建BOM料号申请时不应查询U9C料号。");
        public Task<U9UomQueryResult> QueryUomsAsync(string baseUrl, string token, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("自动创建BOM料号申请时不应查询U9C单位。");
        public Task<U9BusinessBatchResult> PostBatchAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("自动创建BOM料号申请时不应写入U9C。");
        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(string baseUrl, string path, string token, string payloadJson, CancellationToken cancellationToken) =>
            Task.FromResult(new U9CustomerQueryResult(0, null, [], 0));
    }
}
