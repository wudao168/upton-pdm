using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Tests;

public sealed class ProjectTeamPermissionTests
{
    [Fact]
    public async Task MissingOrganizationMembershipsReturnsValidationError()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        var workflow = new PdmWorkflowService(repository, null!, null!, TimeProvider.System);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SetOrganizationMembershipsAsync(
            "admin", null!, Guid.Empty, "admin", UserRole.Administrator, default));
        Assert.Contains("人员至少需要一个所属组织", error.Message);
    }

    [Fact]
    public async Task AdministratorsAndProjectOrExecutionDivisionManagersCanMaintainTeamOwners()
    {
        var repository = new InMemoryPdmRepository(TimeProvider.System);
        await PermissionTestUsers.Ensure(repository, ("admin", UserRole.Administrator));
        var root = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "C", 2, Guid.Parse("c0046500-0000-0000-0000-000000000001"), "团队权限验证", null, new(2026, 10, 3), 1, "admin", "D:/test", "D:/release"), default);
        var division = await repository.SaveOrganizationUnitAsync(new(null, root.OrganizationId!.Value, null, "TEAM-TEST", "团队测试事业部", OrganizationUnitKind.BusinessDivision, true, 1, true), default);
        foreach (var actor in new[] { "pm", "division-manager", "lead", "supervisor", "collaborator" })
        {
            await repository.CreateUserAsync(new(Guid.NewGuid(), actor, actor, "unused", UserRole.Engineer, true), default);
            await repository.SetOrganizationMembershipsAsync(actor, [division.Id], division.Id, default);
        }
        await repository.SetProjectExecutionUnitAsync(root.Id, division.Id, "admin", default);
        await repository.SetMainProjectStaffingAsync(root.Id, new("pm", ["collaborator"], ["lead"]), "admin", default);
        await repository.SetOrganizationUnitManagersAsync(division.Id, "division-manager", [], default);
        await repository.SetRolePermissionsAsync("Engineer", [PermissionCodes.ProjectView, PermissionCodes.ProjectContentView, PermissionCodes.ProjectDesignerAssign,
            PermissionCodes.ProjectStaffingManage, PermissionCodes.ProjectChildManagerAssign, PermissionCodes.ProjectCustomPositionAssign, "project.phase-owners.manage", AuthorizationActions.TechnicalCandidate, ProjectCenterPermissions.Write], default);
        await PermissionTestUsers.Scope(repository, "Engineer", PermissionCodes.ProjectStaffingManage, "primary-project-manager", "division-manager");
        await PermissionTestUsers.Scope(repository, "Engineer", PermissionCodes.ProjectDesignerAssign, "MainDesigner");
        await PermissionTestUsers.Scope(repository, "Engineer", AuthorizationActions.ProjectPhaseOwnersManage, "root-primary-manager", "division-manager");
        var workflow = new PdmWorkflowService(repository, null!, null!, TimeProvider.System);
        Assert.True((await repository.ListProjectsForUserAsync("pm", UserRole.Engineer, default)).Single(project => project.Id == root.Id).CanManageMainStaffing);
        var multipleOwners = await workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> { ["Acceptance"] = "lead、collaborator、lead" }), "pm", UserRole.Engineer, default);
        Assert.Equal("lead、collaborator", multipleOwners.PhaseOwners["Acceptance"]);
        var hardwareOwners = await workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> { ["ElectricalHardware"] = "lead" }), "pm", UserRole.Engineer, default);
        Assert.Equal("lead", hardwareOwners.PhaseOwners["ElectricalHardware"]);
        var child = await repository.CreateSubprojectAsync(new(root.Id, "独立人员子项目", null, 1), default);
        var rootOwners = await workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> {
            ["ElectricalEngineer"] = "lead", ["ElectricalHardware"] = "collaborator", ["MechanicalAssembly"] = "pm", ["ElectricalAssembly"] = "division-manager", ["Acceptance"] = "lead"
        }), "pm", UserRole.Engineer, default);
        var childOwners = await workflow.SetProjectPhaseOwnersAsync(child.Id, new(new Dictionary<string, string> {
            ["ElectricalEngineer"] = "collaborator", ["ElectricalHardware"] = "lead", ["MechanicalAssembly"] = "division-manager", ["ElectricalAssembly"] = "pm"
        }), "pm", UserRole.Engineer, default);
        Assert.Equal("lead", rootOwners.PhaseOwners["ElectricalEngineer"]);
        Assert.Equal("collaborator", childOwners.PhaseOwners["ElectricalEngineer"]);
        var cleared = await workflow.SetProjectPhaseOwnersAsync(child.Id, new(new Dictionary<string, string>(childOwners.PhaseOwners) { ["ElectricalEngineer"] = "" }), "pm", UserRole.Engineer, default);
        Assert.False(cleared.PhaseOwners.ContainsKey("ElectricalEngineer"));
        Assert.Equal("lead", (await repository.FindProjectAsync(root.Id, default))!.PhaseOwners["ElectricalEngineer"]);
        Assert.Equal("pm", cleared.PhaseOwners["ElectricalAssembly"]);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.SetMainProjectStaffingAsync(root.Id, new("collaborator", [], ["lead"]), "pm", UserRole.Engineer, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> { ["Acceptance"] = "lead、missing-user" }), "pm", UserRole.Engineer, default));
        foreach (var actor in new[] { "pm", "division-manager" })
        {
            await workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> { ["Acceptance"] = "pm" }), actor, UserRole.Engineer, default);
            await workflow.SetMainProjectStaffingAsync(root.Id, new("pm", ["collaborator"], ["lead"]), actor, UserRole.Engineer, default);
        }
        foreach (var actor in new[] { "lead", "supervisor", "collaborator" })
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string>()), actor, UserRole.Engineer, default));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.SetMainProjectStaffingAsync(root.Id, new("pm", [], ["lead"]), actor, UserRole.Engineer, default));
        }
        var adminOwners = await workflow.SetProjectPhaseOwnersAsync(child.Id, new(new Dictionary<string, string> { ["Acceptance"] = "lead" }), "admin", UserRole.Administrator, default);
        Assert.Equal("lead", adminOwners.PhaseOwners["Acceptance"]);
        Assert.Equal(["lead"], (await workflow.SetChildProjectDesignersAsync(child.Id, ["lead"], "admin", UserRole.Administrator, default)).Designers);
        await workflow.SetChildProjectDesignersAsync(child.Id, ["lead"], "lead", UserRole.Engineer, default);
        await repository.SetMainProjectStaffingAsync(root.Id, new("admin", [], ["lead"]), "admin", default);
        var reassigned = await workflow.SetMainProjectStaffingAsync(root.Id, new("pm", [], ["lead"]), "admin", UserRole.Administrator, default);
        Assert.Equal("pm", reassigned.PrimaryProjectManager);
        var adminView = await repository.ListProjectsForUserAsync("admin", UserRole.Administrator, default);
        Assert.True(adminView.Single(project => project.Id == root.Id).CanManageMainStaffing);
        Assert.True(adminView.Single(project => project.Id == child.Id).CanAssignDesigners);
        Assert.True(adminView.Single(project => project.Id == child.Id).CanManagePhaseOwners);
        await Assert.ThrowsAsync<PdmRuleException>(() => workflow.SetProjectPhaseOwnersAsync(root.Id, new(new Dictionary<string, string> { ["Acceptance"] = "missing-user" }), "admin", UserRole.Administrator, default));

        var childContext = (await AuthorizationPolicy.CreateContextAsync(repository, child.Id, "supervisor", default))!;
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        var asChildLead = childContext with { Project = childContext.Project with { DesignLead = "supervisor", DesignLeads = ["supervisor"] } };
        Assert.True(AuthorizationPolicy.ApplyCapabilities(settings, asChildLead).CanAssignDesigners);
        Assert.False(AuthorizationPolicy.ApplyCapabilities(settings, childContext with { Project = childContext.Root }).CanAssignDesigners);
        Assert.False(AuthorizationPolicy.ApplyCapabilities(settings, childContext with { Project = childContext.Project with { Id = Guid.NewGuid() } }).CanAssignDesigners);
    }
}
