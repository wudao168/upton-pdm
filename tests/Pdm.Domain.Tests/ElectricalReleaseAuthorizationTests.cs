using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Domain.Tests;

public sealed class ElectricalReleaseAuthorizationTests
{
    private const string Actor = "electrical-release-operator";
    private const string Template = "HardwareEngineer";
    private const UserRole Role = UserRole.Engineer;

    [Theory]
    [InlineData(ReleaseScope.ElectricalLongLead)]
    [InlineData(ReleaseScope.ElectricalFormal)]
    [InlineData(ReleaseScope.ElectricalSupplement)]
    public async Task Each_action_requires_the_current_grant_and_the_actual_project_electrical_assignment(ReleaseScope scope)
    {
        var (repository, workflow, project) = await CreateAsync();
        var package = await DraftAsync(repository, project.Id, scope);
        Assert.False(await AuthorizationPolicy.CanAsync(repository, project.Id, Actor, PermissionCodes.ReleaseManage, default));
        Assert.True(await AuthorizationPolicy.CanAsync(repository, project.Id, Actor, ElectricalReleasePermissions.Delete, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.RetryLongLeadU9Async(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DemandReleasePreviewRetryAsync(package.Id, Actor, Role, default));

        var child = await repository.CreateSubprojectAsync(new(project.Id, "单独分配", null, 1), default);
        var other = await DraftAsync(repository, child.Id, scope);
        await DeniedAsync(workflow, other);
        await repository.SetProjectPhaseOwnersAsync(project.Id, new Dictionary<string, string>(), "admin", default);
        await DeniedAsync(workflow, package);
        await AssignAsync(repository, project.Id);
        try
        {
            var company = Guid.NewGuid();
            TenantContext.Set(new(Guid.NewGuid(), company, company, Actor, Template, false, new HashSet<string>()));
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.CreateScopedReleasePackageAsync(
                project.Id, null, "", "", "", "", null, scope, [], Actor, Role, default));
        }
        finally { TenantContext.Clear(); }

        var granted = await repository.GetAuthorizationSettingsAsync(default);
        await PermissionTestUsers.Revoke(repository, Template, "bom.electrical.row.update");
        await DeniedAsync(workflow, package);
        var revoked = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(revoked with { Templates = granted.Templates }, revoked.Revision, default);
        await PermissionTestUsers.Revoke(repository, Template, ElectricalReleasePermissions.Edit);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.UpdateReleasePackageDraftAsync(package.Id, "", [], null, Actor, Role, default));
        await workflow.DeleteReleasePackageDraftAsync(package.Id, Actor, Role, default);
        Assert.Null(await repository.FindReleasePackageAsync(package.Id, default));
        Assert.NotNull(await repository.FindReleasePackageAsync(other.Id, default));
    }

    [Fact]
    public async Task Electrical_grants_do_not_operate_on_other_scopes_or_change_an_already_published_package()
    {
        var (repository, workflow, project) = await CreateAsync();
        foreach (var scope in Enum.GetValues<ReleaseScope>().Where(scope => !ElectricalReleasePermissions.IsElectrical(scope)))
        {
            var package = await DraftAsync(repository, project.Id, scope);
            await DeniedAsync(workflow, package);
            Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(package.Id, default))!.State);
        }
        var published = await DraftAsync(repository, project.Id, ReleaseScope.ElectricalFormal, ReleasePackageState.Published);
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.UpdateReleasePackageDraftAsync(published.Id, "", [], null, Actor, Role, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.SubmitReleasePackageAsync(published.Id, Actor, Role, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.WithdrawReleasePackageAsync(published.Id, Actor, Role, "撤回", default));
        await Assert.ThrowsAsync<PdmConflictException>(() => workflow.DeleteReleasePackageDraftAsync(published.Id, Actor, Role, default));
        Assert.Equal(published, await repository.FindReleasePackageAsync(published.Id, default));
    }

    private static async Task DeniedAsync(PdmWorkflowService workflow, ReleasePackage package)
    {
        if (package.Scope is not (ReleaseScope.LegacyCombined or ReleaseScope.Nameplate))
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.CreateScopedReleasePackageAsync(
                package.ProjectId, null, "", "", "", "", null, package.Scope, [], Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.UpdateReleasePackageDraftAsync(package.Id, "", [], null, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.SubmitReleasePackageAsync(package.Id, Actor, Role, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.WithdrawReleasePackageAsync(package.Id, Actor, Role, "撤回", default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => workflow.DeleteReleasePackageDraftAsync(package.Id, Actor, Role, default));
    }

    private static Task<ReleasePackage> DraftAsync(IPdmRepository repository, Guid projectId, ReleaseScope scope,
        ReleasePackageState state = ReleasePackageState.Draft) =>
        repository.CreateReleasePackageAsync(new(Guid.NewGuid(), projectId, $"RP-{Guid.NewGuid():N}", state,
            null, "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = scope, LocksDocuments = false }, default);

    private static async Task AssignAsync(IPdmRepository repository, Guid id) =>
        await repository.SetProjectPhaseOwnersAsync(id, new Dictionary<string, string> { ["ElectricalHardware"] = Actor }, "admin", default);

    private static async Task<(IPdmRepository, PdmWorkflowService, Project)> CreateAsync()
    {
        var repository = BusinessTestRepository.Create(TimeProvider.System);
        var project = await repository.CreateNumberedProjectAsync(new(Guid.Parse("70000000-0000-0000-0000-000000000001"), "C", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "独立电气发布", null, new(2026, 10, 1), 1, "admin", "C:/test", "C:/release"), default);
        await repository.CreateUserAsync(new(Guid.NewGuid(), Actor, "电气发布人员", "unused", Role, true, RoleCode: Template, CompanyId: project.OrganizationId), default);
        var settings = AuthorizationPolicy.UpdateRole(await repository.GetAuthorizationSettingsAsync(default), Template, ElectricalReleasePermissions.Codes);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.RoleCode != Template ? t : t with
            {
                Grants = t.Grants.Select(g => g with { Scopes = ElectricalReleasePermissions.Codes.Contains(g.Permission) ? ["current-hardware"] : ["company"] }).ToArray()
            }).ToArray()
        }, settings.Revision, default);
        await AssignAsync(repository, project.Id);
        return (repository, new PdmWorkflowService(repository, null!, null!, TimeProvider.System), project);
    }
}
