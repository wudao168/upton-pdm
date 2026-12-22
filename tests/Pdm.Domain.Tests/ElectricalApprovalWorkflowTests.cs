using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ElectricalApprovalWorkflowTests
{
    private const string Template = "HardwareEngineer";
    private const string Manager = "electrical-lead";
    private const string First = "peer-1";
    private const string Second = "peer-2";
    private const string Final = "final";
    private const UserRole Role = UserRole.Engineer;
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");

    [Theory]
    [InlineData(ApprovalDecision.Approved)]
    [InlineData(ApprovalDecision.Rejected)]
    public async Task Manager_uses_one_peer_without_project_assignment_and_only_one_decision_wins(ApprovalDecision secondDecision)
    {
        var fixture = await CreateAsync(Manager);
        var (repository, service, draft) = fixture;
        var submitted = await fixture.Submit(Manager);
        Assert.Equal(Manager, submitted.ApprovalTasks[0].DecisionBy);
        var task = submitted.ApprovalTasks[1];
        var final = submitted.ApprovalTasks[2];
        Assert.Equal(new[] { First, Second }, task.Participants!.Members);
        Assert.False(task.Participants.RequireAll);
        Assert.False(await AuthorizationPolicy.CanAsync(repository, draft.ProjectId, First, ElectricalReleasePermissions.View, default));
        var pending = Assert.Single(await repository.ListPendingApprovalTasksAsync(draft.ProjectId, default));
        Assert.True(pending.ElectricalApproval);
        var notifications = (await repository.ListUnreadReleaseNotificationsAsync(null, default)).Where(item => item.Category == "ReleaseApprovalPending").ToArray();
        Assert.Equal(new[] { First, Second }, notifications.Select(item => item.Recipient).Order());
        Assert.Empty(await ReleaseManagementNotifications.ReviewLegacyAsync(repository, notifications, default));
        foreach (var actor in new[] { First, Second })
        {
            Assert.True(ElectricalApprovalPolicy.CanDecide(pending, (await repository.FindUserAsync(actor, default))!,
                await repository.GetAuthorizationSettingsAsync(default), Company));
            Assert.True(await ElectricalApprovalPolicy.CanDecideAsync(repository, submitted, task.Id, actor, default));
        }
        foreach (var actor in new[] { Manager, "admin", Final, "disabled" })
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(task, actor));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(task, Manager, ApprovalDecision.Rejected));
        var account = (await repository.FindUserAsync(Second, default))!;
        var authorization = await repository.GetAuthorizationSettingsAsync(default);
        Assert.False(ElectricalApprovalPolicy.CanDecide(pending, account with { CompanyId = Guid.NewGuid() }, authorization, Company));
        Assert.False(ElectricalApprovalPolicy.CanDecide(pending, account with { IsActive = false }, authorization, Company));
        Assert.False(ElectricalApprovalPolicy.CanDecide(pending, account with { RoleCode = "Administrator", RoleCodes = [] }, authorization, Company));
        Assert.Empty(await service.ListApprovalTransferCandidatesAsync(task.Id, Second, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => service.TransferApprovalAsync(task.Id, Second, Manager, "转交", default));
        Assert.False(await service.CanEmergencyDecideAsync(task.Id, "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.EmergencyDecideAsync(task.Id, "admin", UserRole.Administrator,
            ApprovalDecision.Approved, "代批", default));
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> Race(string actor, ApprovalDecision decision)
        {
            await gate.Task;
            try { await fixture.Sign(task, actor, decision); return true; }
            catch (PdmConflictException) { return false; }
        }
        var racers = new[] { Race(First, ApprovalDecision.Approved), Race(Second, secondDecision) };
        gate.SetResult();
        var results = await Task.WhenAll(racers);
        Assert.Single(results, succeeded => succeeded);
        var advanced = (await repository.FindReleasePackageAsync(draft.Id, default))!;
        Assert.Equal(results[0] ? First : Second, advanced.ApprovalTasks[1].DecisionBy);
        Assert.Equal(results[0] ? ApprovalDecision.Approved : secondDecision, advanced.ApprovalTasks[1].Decision);
        var cleanup = await ReleaseManagementNotifications.ReviewLegacyAsync(repository, notifications, default);
        Assert.Equal(2, cleanup.Count);
        Assert.All(cleanup, decision => Assert.True(decision.Resolved));
        if (advanced.ApprovalTasks[1].Decision == ApprovalDecision.Rejected)
        {
            Assert.Equal(ReleasePackageState.Rejected, advanced.State);
            Assert.Empty(await repository.ListPendingApprovalTasksAsync(draft.ProjectId, default));
            return;
        }
        Assert.Equal(ReleasePackageState.Approval, advanced.State);
        Assert.Single(advanced.ApprovalTasks[1].Participants!.Signatures);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(final, First));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(final, "admin"));
        Assert.Equal(ReleasePackageState.Publishing, (await fixture.Sign(final, Final)).State);
    }

    [Fact]
    public async Task Submit_and_resubmit_recompute_the_actual_submitter_but_keep_the_frozen_workflow_and_task_ids()
    {
        var fixture = await CreateAsync(Manager);
        var (repository, service, draft) = fixture;
        await fixture.Assign(First);
        var submitted = await fixture.Submit(First);
        var approval = submitted.ApprovalTasks[1];
        Assert.Equal(Manager, Assert.Single(approval.Participants!.Members));
        Assert.Equal(First, submitted.ApprovalTasks[0].Assignee);
        Assert.Equal(First, submitted.ApprovalTasks[0].DecisionBy);
        Assert.Equal(draft.WorkflowVersion, submitted.WorkflowVersion);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(approval, First, ApprovalDecision.Rejected));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(approval, Second));
        var rejected = await fixture.Sign(approval, Manager, ApprovalDecision.Rejected);
        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        await fixture.Assign(Manager);
        var retried = await fixture.Submit(Manager);
        Assert.Equal(draft.WorkflowVersion, retried.WorkflowVersion);
        Assert.Equal(draft.ApprovalTasks.Select(task => task.Id), retried.ApprovalTasks.Select(task => task.Id));
        Assert.Equal(new[] { First, Second }, retried.ApprovalTasks[1].Participants!.Members);
        Assert.Null(retried.ApprovalTasks[1].Decision);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(approval, Manager));
        await PermissionTestUsers.Revoke(repository, Template, ElectricalApprovalPermissions.Supervisor);
        Assert.True(await ElectricalApprovalPolicy.CanDecideAsync(repository, retried, approval.Id, First, default));
        var withdrawn = await service.WithdrawReleasePackageAsync(draft.Id, Manager, Role, "调整", default);
        Assert.Equal(ReleasePackageState.Draft, withdrawn.State);
        Assert.False(await ElectricalApprovalPolicy.CanDecideAsync(repository, withdrawn, approval.Id, First, default));
        var fresh = await fixture.Submit(Manager);
        await fixture.Sign(fresh.ApprovalTasks[1], First);
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Sign(fresh.ApprovalTasks[1], Second));
    }

    [Fact]
    public async Task Old_drafts_keep_old_nodes_and_invalid_review_settings_are_rejected()
    {
        var fixture = await CreateAsync(First, false);
        var (repository, service, draft) = fixture;
        await Assert.ThrowsAsync<PdmRuleException>(() => ConfigureAsync(repository, service, ["missing-role"]));
        await Assert.ThrowsAsync<PdmRuleException>(() => ConfigureAsync(repository, service, [Template], conditional: true));
        var submitted = await fixture.Submit(First);
        Assert.False(ElectricalApprovalPolicy.IsManaged(submitted));
        Assert.Equal(draft.WorkflowVersion, submitted.WorkflowVersion);
        Assert.False(Assert.Single(await repository.ListPendingApprovalTasksAsync(draft.ProjectId, default)).ElectricalApproval);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Sign(submitted.ApprovalTasks[1], Manager));
    }

    private sealed record Fixture(InMemoryPdmRepository Repository, PdmWorkflowService Service, ReleasePackage Package)
    {
        public Task<ReleasePackage> Submit(string actor) => Service.SubmitReleasePackageAsync(Package.Id, actor, Role, default);
        public Task<ReleasePackage> Sign(ApprovalTask task, string actor, ApprovalDecision decision = ApprovalDecision.Approved)
            => Service.DecideAsync(task.Id, actor, Role, decision, "核对意见", default, publishImmediately: false, electricalOnly: true);
        public Task Assign(string actor) => Repository.SetProjectPhaseOwnersAsync(Package.ProjectId,
            new Dictionary<string, string> { ["ElectricalHardware"] = actor }, "admin", default);
    }

    private static async Task ConfigureAsync(InMemoryPdmRepository repository, PdmWorkflowService service, string[] codes, bool conditional = false)
    {
        var settings = await repository.GetSystemSettingsAsync(default);
        await service.UpdateSystemSettingsAsync(WithLegacyElectrical(settings, codes, conditional),
            "admin", UserRole.Administrator, default);
    }

    private static PdmSystemSettings WithLegacyElectrical(PdmSystemSettings settings, string[]? codes, bool conditional = false)
    {
        var legacy = settings.ApprovalWorkflows.Electrical with
        {
            Layout = null,
            Steps = [
                new(ApprovalStage.HardwareEngineer, "提交人自检", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.HardwareSupervisor, "硬件主管审核", ApprovalAssigneeSource.PrimaryUnitManager)
                    { SelfReviewRoleCodes = codes, ConditionRole = conditional ? Template : null },
                new(ApprovalStage.StandardizationSupervisor, "标准化主管批准", ApprovalAssigneeSource.ParentUnitManager)]
        };
        return settings with { ApprovalWorkflows = settings.ApprovalWorkflows with { Electrical = legacy } };
    }

    private static async Task<Fixture> CreateAsync(string author, bool managed = true)
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var service = new PdmWorkflowService(repository, null!, new Publisher(), TimeProvider.System);
        var seed = Assert.Single(await repository.ListProjectsAsync(default));
        var project = await repository.CreateNumberedProjectAsync(new(Company, "C", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "电气互审", null, new(2026, 10, 1), 1, "admin", "C:/test", "C:/release"), default);
        var division = await repository.SaveOrganizationUnitAsync(new(null, Company, null, "DIV", "上级部门", OrganizationUnitKind.BusinessDivision, true, 0), default);
        var department = await repository.SaveOrganizationUnitAsync(new(null, Company, division.Id, "DEPT", "硬件", OrganizationUnitKind.Department, true, 0), default);
        foreach (var actor in new[] { Manager, First, Second, Final, "disabled" })
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "审核人", "unused", actor == Final ? UserRole.Approver : Role,
                actor != "disabled", RoleCode: actor == Final ? "Approver" : Template, CompanyId: Company), default);
            if (actor != "disabled")
            {
                var unit = actor == Final || actor == Second ? division.Id : department.Id;
                await repository.SetOrganizationMembershipsAsync(actor, [unit], unit, default);
            }
        }
        await repository.SetOrganizationUnitManagersAsync(department.Id, Manager, [], default);
        await repository.SetOrganizationUnitManagersAsync(division.Id, Final, [], default);
        var auth = AuthorizationPolicy.UpdateRole(await repository.GetAuthorizationSettingsAsync(default), Template,
            [.. ElectricalReleasePermissions.Codes, ElectricalApprovalPermissions.Supervisor, AuthorizationActions.BusinessNotifications]);
        auth = AuthorizationPolicy.UpdateRole(auth, "Approver", [ElectricalApprovalPermissions.Final, AuthorizationActions.BusinessNotifications]);
        await repository.SaveAuthorizationSettingsAsync(auth with
        {
            Templates = auth.Templates.Select(t => t.RoleCode != Template ? t : t with
            {
                Grants = t.Grants.Select(g => g with { Scopes = ElectricalReleasePermissions.Codes.Contains(g.Permission) ? ["current-hardware"] : ["company"] }).ToArray()
            }).ToArray()
        }, auth.Revision, default);
        await repository.SetProjectPhaseOwnersAsync(project.Id, new Dictionary<string, string> { ["ElectricalHardware"] = author }, "admin", default);
        var currentSettings = await repository.GetSystemSettingsAsync(default);
        // Recreate the settings under which persisted historical packages were originally frozen.
        await repository.UpdateSystemSettingsAsync(WithLegacyElectrical(currentSettings, managed ? [Template] : null), default);
        var item = (await repository.GetBomAsync(seed.Id, BomKind.Electrical, default)).First() with
            { Id = Guid.NewGuid(), ProjectId = project.Id, SourceDocumentId = null, Source = "Manual", Quantity = 2 };
        await repository.ReplaceBomAsync(project.Id, BomKind.Electrical, [item], default);
        var package = await service.CreateScopedReleasePackageAsync(project.Id, null, "", "", "前期下发", "", null,
            ReleaseScope.ElectricalLongLead, [item.Id], author, Role, default);
        await repository.UpdateSystemSettingsAsync(currentSettings, default);
        return new(repository, service, package);
    }

    private sealed class Publisher : IReleasePackagePublisher
    {
        public Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
        public Task<ReleasePublication> PublishAsync(ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
