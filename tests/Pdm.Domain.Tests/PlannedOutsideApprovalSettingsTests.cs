using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    [Fact]
    public async Task PlannedOutsideApproval_RejectResubmitUsesLatestRouteButCurrentReviewKeepsItsOriginalAssignees()
    {
        var (repository, _, items) = await SelectionFixtureAsync();
        var materials = new InMemoryMaterialRepository(TimeProvider.System);
        await AddApprovedStandardMaterialAsync(materials, items[0].DrawingNumber, "M1", "B");
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(),
            TimeProvider.System, materialRepository: materials);
        var original = await repository.GetSystemSettingsAsync(default);
        var standard = JsonSerializer.Serialize(original.ApprovalWorkflows.Standard);
        async Task<ApprovalWorkflowTemplate> Configure(string reviewer, bool withFinal)
        {
            var settings = await repository.GetSystemSettingsAsync(default);
            var template = settings.ApprovalWorkflows.ForPlannedOutsidePurchase();
            var steps = new List<ApprovalWorkflowStepTemplate>
            {
                template.Steps[0], new(ApprovalStage.MainDesigner, "计划外购买复核", ApprovalAssigneeSource.FixedUser, reviewer)
            };
            if (withFinal) steps.Add(new(ApprovalStage.MechanicalSupervisor, "计划外终审", ApprovalAssigneeSource.FixedUser, "mechanical-supervisor"));
            var saved = await workflow.UpdateSystemSettingsAsync(settings with
            {
                ApprovalWorkflows = settings.ApprovalWorkflows with { PlannedOutsidePurchase = template with { Steps = steps, Layout = null } }
            }, "admin", UserRole.Administrator, default);
            Assert.Equal(standard, JsonSerializer.Serialize(saved.ApprovalWorkflows.Standard));
            return saved.ApprovalWorkflows.ForPlannedOutsidePurchase();
        }

        var request = new OutsidePurchaseInput("customer", "备件", "售后", [new(items[0].Id, null, BomKind.Standard, 3)]);
        var draft = await workflow.SaveOutsidePurchaseAsync(ProjectId, null, request, "admin", UserRole.Administrator, default);
        Task<ReleasePackage> Submit() => workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        Task<ReleasePackage> Decide(ApprovalTask task, string user, ApprovalDecision decision) =>
            workflow.DecideAsync(task.Id, user, UserRole.Approver, decision, decision == ApprovalDecision.Approved ? "通过" : "重新核对数量",
                default, publishImmediately: false);
        var v1 = await Configure("mechanical-supervisor", false);
        var first = await Submit();
        Assert.Equal(v1.Version, first.WorkflowVersion);
        Assert.Equal("mechanical-supervisor", first.ApprovalTasks[1].Assignee);
        await Assert.ThrowsAsync<PdmConflictException>(Submit);
        var v2 = await Configure("standardization-supervisor", true);
        Assert.Equal(v1.Version + 1, v2.Version);
        var frozen = (await repository.FindReleasePackageAsync(draft.Id, default))!;
        Assert.Equal(v1.Version, frozen.WorkflowVersion);
        Assert.Equal(2, frozen.ApprovalTasks.Count);
        await Assert.ThrowsAsync<PdmRuleException>(() => Decide(first.ApprovalTasks[1], "standardization-supervisor", ApprovalDecision.Rejected));
        var rejected = await Decide(first.ApprovalTasks[1], "mechanical-supervisor", ApprovalDecision.Rejected);
        Assert.Equal(ReleasePackageState.Rejected, rejected.State);
        Assert.Equal("重新核对数量", rejected.ApprovalTasks[1].Comment);
        var second = await Submit();
        Assert.Equal(v2.Version, second.WorkflowVersion);
        Assert.Equal(3, second.ApprovalTasks.Count);
        Assert.Equal("standardization-supervisor", second.ApprovalTasks[1].Assignee);
        Assert.Equal("mechanical-supervisor", second.ApprovalTasks[2].Assignee);
        Assert.Empty(first.ApprovalTasks.Select(t => t.Id).Intersect(second.ApprovalTasks.Select(t => t.Id)));
        await Assert.ThrowsAsync<PdmConflictException>(() => Decide(second.ApprovalTasks[2], "mechanical-supervisor", ApprovalDecision.Approved));
        var reviewed = await Decide(second.ApprovalTasks[1], "standardization-supervisor", ApprovalDecision.Approved);
        Assert.Equal(ReleasePackageState.Approval, reviewed.State);
        var approved = await Decide(second.ApprovalTasks[2], "mechanical-supervisor", ApprovalDecision.Approved);
        Assert.Equal(ReleasePackageState.Publishing, approved.State);
        Assert.Equal(3m, Assert.Single(approved.PlannedOutsidePurchase!.Items).Quantity);
    }

    [Fact]
    public void PlannedOutsideApproval_SeedsOnceFromCurrentStandardIncludingLayoutConditionsAndEmergencyRules()
    {
        var defaults = ReleaseApprovalSettings.UseOrganizationHierarchy(null);
        Assert.Equal(defaults.Standard!.Steps, defaults.ForPlannedOutsidePurchase().Steps);
        var standard = defaults.Standard with
        {
            Version = 9,
            EmergencyRoleCodes = ["Approver"],
            Steps = [defaults.Standard.Steps[0], new(ApprovalStage.MainDesigner, "原定审批", ApprovalAssigneeSource.ProjectDesignLead)],
            Layout = [
                new("self", "Approval", "自检", ApprovalStage.MechanicalEngineer),
                new("decision", "Condition", "数量判断", Branches: [
                    new("large", "多行", new("All", [new("ItemCount", "Gt", "1")]),
                        [new("approve", "Approval", "原定审批", ApprovalStage.MainDesigner)]),
                    new("other", "其他", null, [])])]
        };
        var legacy = defaults with { Standard = standard, PlannedOutsidePurchase = null };
        var upgraded = ReleaseApprovalSettings.UseOrganizationHierarchy(legacy);
        var outside = upgraded.ForPlannedOutsidePurchase();
        Assert.Equal(ReleaseApprovalSettings.PlannedOutsidePurchaseCode, outside.Code);
        Assert.Equal("计划外购买审批", outside.Name);
        Assert.Equal(1, outside.Version);
        Assert.Equal(standard.Steps, outside.Steps);
        Assert.Equal(standard.EmergencyRoleCodes, outside.EmergencyRoleCodes);
        Assert.Equal(standard.Layout, outside.Layout);
        var later = upgraded with { Standard = defaults.Standard };
        var restored = ReleaseApprovalSettings.UseOrganizationHierarchy(
            JsonSerializer.Deserialize<ReleaseApprovalSettings>(JsonSerializer.Serialize(later)));
        Assert.Equal(JsonSerializer.Serialize(outside), JsonSerializer.Serialize(restored.ForPlannedOutsidePurchase()));
        Assert.Equal(restored, ReleaseApprovalSettings.UseOrganizationHierarchy(restored));
    }

    [Fact]
    public async Task PlannedOutsideApproval_SavesSeparately_ProtectsLegacyUpdatesAndValidatesTargets()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var original = await repository.GetSystemSettingsAsync(default);
        var flows = original.ApprovalWorkflows;
        var outside = flows.ForPlannedOutsidePurchase();
        var revised = outside with
        {
            Steps = [outside.Steps[0], new(ApprovalStage.MechanicalSupervisor, "计划外复核", ApprovalAssigneeSource.FixedUser, "mechanical-supervisor")]
        };
        var input = original with { ApprovalWorkflows = flows with { PlannedOutsidePurchase = revised } };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            workflow.UpdateSystemSettingsAsync(input, "mechanical-supervisor", UserRole.Approver, default));
        var saved = await workflow.UpdateSystemSettingsAsync(input, "admin", UserRole.Administrator, default);
        var first = saved.ApprovalWorkflows.ForPlannedOutsidePurchase();
        Assert.Equal(outside.Version + 1, first.Version);
        Assert.Equal("计划外复核", first.Steps[1].Name);
        Assert.Equal(JsonSerializer.Serialize(flows.Standard), JsonSerializer.Serialize(saved.ApprovalWorkflows.Standard));

        var standard = flows.Standard!;
        var legacy = saved.ApprovalWorkflows with
        {
            PlannedOutsidePurchase = null,
            Standard = standard with { Steps = [standard.Steps[0], standard.Steps[1] with { Name = "标准件独立复核" }] }
        };
        await workflow.UpdateSystemSettingsAsync(saved with { ApprovalWorkflows = legacy }, "admin", UserRole.Administrator, default);
        var current = await repository.GetSystemSettingsAsync(default);
        Assert.Equal("标准件独立复核", current.ApprovalWorkflows.Standard!.Steps[1].Name);
        Assert.Equal(JsonSerializer.Serialize(first), JsonSerializer.Serialize(current.ApprovalWorkflows.ForPlannedOutsidePurchase()));
        var invalid = first with { Steps = [first.Steps[0], first.Steps[1] with { FixedAssignee = "unknown-assignee" }] };
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateSystemSettingsAsync(
            current with { ApprovalWorkflows = current.ApprovalWorkflows with { PlannedOutsidePurchase = invalid } },
            "admin", UserRole.Administrator, default));
        Assert.Contains("计划外购买审批", error.Message);
        Assert.Equal(first.Version, (await repository.GetSystemSettingsAsync(default)).ApprovalWorkflows.ForPlannedOutsidePurchase().Version);
    }
}
