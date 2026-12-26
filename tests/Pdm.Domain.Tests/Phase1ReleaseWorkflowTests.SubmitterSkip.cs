using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private static async Task<PendingApprovalTask[]> PendingForAsync(IPdmRepository repository, ReleasePackage package) =>
        (await repository.ListPendingApprovalTasksAsync(package.ProjectId, default))
            .Where(t => t.ReleasePackageId == package.Id).ToArray();

    private static void AssertSubmitterSkipped(ApprovalTask task)
    {
        Assert.True(task.IsSubmitterSkipped);
        Assert.Equal(ApprovalDecision.Approved, task.Decision);
        Assert.Null(task.DecisionBy);
        Assert.Equal("发起人与审批人相同，自动跳过", task.Comment);
        Assert.NotNull(task.DecidedAt);
        Assert.Empty(task.Participants?.Signatures ?? []);
        Assert.False(task.IsEmergencySubstitute);
    }

    [Theory]
    [InlineData(ReleaseScope.StandardFormal)]
    [InlineData(ReleaseScope.StandardLongLead)]
    public async Task SubmitterSkip_OnlySupervisorGetsPendingTaskAndReminderEvenOnResubmission(ReleaseScope scope)
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        // 仅管理员身份默认不接收业务消息。使用能收消息的测试人员才能验证没有误发。
        await repository.UpdateUserAsync("admin", "兼任工程师", UserRole.Administrator, "Administrator", ["Administrator", "Engineer"], true, default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            scope, [items[0].Id], "admin", UserRole.Administrator, default);
        var lead = draft.ApprovalTasks.Single(t => t.Stage == ApprovalStage.MainDesigner);
        var supervisor = draft.ApprovalTasks.Single(t => t.Stage == ApprovalStage.MechanicalSupervisor);
        Assert.Equal("admin", lead.Assignee);
        Assert.Null(lead.Decision);

        async Task Submit(int round)
        {
            var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
            Assert.Equal(ReleasePackageState.Approval, submitted.State);
            Assert.Equal(draft.ApprovalTasks.Select(t => t.Id), submitted.ApprovalTasks.Select(t => t.Id));
            Assert.Equal("admin", submitted.ApprovalTasks[0].DecisionBy);
            AssertSubmitterSkipped(submitted.ApprovalTasks.Single(t => t.Id == lead.Id));
            var pending = Assert.Single(await PendingForAsync(repository, draft));
            Assert.Equal(supervisor.Id, pending.Id);
            Assert.Equal(supervisor.Assignee, pending.Assignee);
            Assert.Equal("admin", pending.SubmittedBy);
            Assert.DoesNotContain(await repository.ListUserNotificationsAsync("admin", 100, default),
                n => n.ReleasePackageId == draft.Id && n.Category == "ReleaseApprovalPending");
            var notices = (await repository.ListUserNotificationsAsync(supervisor.Assignee, 100, default))
                .Where(n => n.ReleasePackageId == draft.Id && n.Category == "ReleaseApprovalPending").ToArray();
            Assert.Equal(round, notices.Length);
            Assert.All(notices, n => Assert.Contains(supervisor.Id.ToString("N"), n.SourceKey));
            await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DecideAsync(lead.Id, "admin",
                UserRole.Administrator, ApprovalDecision.Approved, "过期节点", default));
        }

        await Submit(1);
        var rejected = await workflow.DecideAsync(supervisor.Id, supervisor.Assignee, UserRole.Approver,
            ApprovalDecision.Rejected, "请复核", default);
        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        Assert.Empty(await PendingForAsync(repository, draft));
        await Submit(2);
        var withdrawn = await workflow.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "调整", default);
        Assert.Empty(await PendingForAsync(repository, draft));
        Assert.All(withdrawn.ApprovalTasks, t =>
        {
            Assert.Null(t.Decision);
            Assert.Null(t.Comment);
            Assert.False(t.IsSubmitterSkipped);
        });
        await Submit(3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SubmitterSkip_ConsecutiveMatchingStepsWaitForPriorApprovalAndStopAtManualFinal(bool startsWithOther)
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        await repository.UpdateUserAsync("admin", "兼任工程师", UserRole.Administrator, "Administrator", ["Administrator", "Engineer"], true, default);
        var settings = await repository.GetSystemSettingsAsync(default);
        var template = settings.ApprovalWorkflows.Standard!;
        var steps = new List<ApprovalWorkflowStepTemplate> { template.Steps[0] };
        if (startsWithOther)
            steps.Add(new(ApprovalStage.StandardizationSupervisor, "独立复核", ApprovalAssigneeSource.FixedUser, "standardization-supervisor"));
        steps.Add(new(ApprovalStage.MainDesigner, "主设审核", ApprovalAssigneeSource.ProjectDesignLead)
            { CopyOnApproval = new("Submitter", "", "主设节点已处理") });
        steps.Add(new(ApprovalStage.HardwareSupervisor, "部门复核", ApprovalAssigneeSource.FixedUser, "admin"));
        steps.Add(new(ApprovalStage.MechanicalSupervisor, "终审", ApprovalAssigneeSource.FixedUser, "admin"));
        await workflow.UpdateSystemSettingsAsync(settings with
        {
            ApprovalWorkflows = settings.ApprovalWorkflows with { Standard = template with { Steps = steps } }
        }, "admin", UserRole.Administrator, default);
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        var current = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        if (startsWithOther)
        {
            Assert.Equal(ReleasePackageState.ProcessReview, current.State);
            Assert.All(current.ApprovalTasks.Skip(1), t => Assert.Null(t.Decision));
            var reviewer = Assert.Single(await PendingForAsync(repository, draft));
            Assert.Equal("standardization-supervisor", reviewer.Assignee);
            current = await workflow.DecideAsync(reviewer.Id, reviewer.Assignee, UserRole.Approver,
                ApprovalDecision.Approved, "已核对", default, publishImmediately: false);
            Assert.Equal(reviewer.Assignee, current.ApprovalTasks[1].DecisionBy);
        }
        Assert.Equal(ReleasePackageState.Approval, current.State);
        AssertSubmitterSkipped(current.ApprovalTasks[^3]);
        AssertSubmitterSkipped(current.ApprovalTasks[^2]);
        var final = Assert.Single(current.ApprovalTasks, t => t.Decision is null);
        Assert.Equal(ApprovalStage.MechanicalSupervisor, final.Stage);
        Assert.Equal("admin", final.Assignee);
        Assert.Equal(final.Id, Assert.Single(await PendingForAsync(repository, draft)).Id);
        var messages = (await repository.ListUserNotificationsAsync("admin", 100, default))
            .Where(n => n.ReleasePackageId == draft.Id).ToArray();
        var notice = Assert.Single(messages, n => n.Category == "ReleaseApprovalPending");
        Assert.Contains(final.Id.ToString("N"), notice.SourceKey);
        var copy = Assert.Single(messages, n => n.Category == "ApprovalNodeCopy");
        Assert.Contains(current.ApprovalTasks[^3].Id.ToString("N"), copy.SourceKey);
        Assert.Equal("主设节点已处理", copy.Content);
        var approved = await workflow.DecideAsync(final.Id, final.Assignee, UserRole.Administrator,
            ApprovalDecision.Approved, "终审确认", default, publishImmediately: false);
        Assert.Equal(ReleasePackageState.Publishing, approved.State);
        Assert.Equal("admin", approved.ApprovalTasks[^1].DecisionBy);
        Assert.False(approved.ApprovalTasks[^1].IsSubmitterSkipped);
        Assert.Empty(await PendingForAsync(repository, draft));
    }

    [Fact]
    public async Task SubmitterSkip_ResubmissionUsesActualSubmitterNotDraftCreator()
    {
        var (repository, workflow, items) = await SelectionFixtureAsync();
        await PermissionTestUsers.Ensure(repository, ("submitter", UserRole.Administrator));
        var draft = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.StandardFormal, [items[0].Id], "admin", UserRole.Administrator, default);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        AssertSubmitterSkipped(submitted.ApprovalTasks[1]);
        await workflow.WithdrawReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, "改由其他人送审", default);
        var resubmitted = await workflow.SubmitReleasePackageAsync(draft.Id, "submitter", UserRole.Administrator, default);
        Assert.Equal("submitter", resubmitted.ApprovalTasks[0].DecisionBy);
        Assert.Null(resubmitted.ApprovalTasks[1].Decision);
        var pending = Assert.Single(await PendingForAsync(repository, draft));
        Assert.Equal(draft.ApprovalTasks[1].Id, pending.Id);
        Assert.Equal("admin", pending.Assignee);
        Assert.Equal("submitter", pending.SubmittedBy);
    }
}
