using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using static Upton.Pdm.Domain.Tests.BomHeaderServiceTests;

namespace Upton.Pdm.Domain.Tests;

[Collection("BomHeader automatic queue")]
public sealed class BomMasterApplicationTests
{
    private const UserRole Admin = UserRole.Administrator;
    private const ProjectBomHeaderKind Master = ProjectBomHeaderKind.Master;
    private const string ApplyPermission = PermissionCodes.BomMasterApply;
    private readonly InMemoryMaterialRepository materials;
    private readonly InMemoryPdmRepository repository;
    private readonly AvailableCodeClient client;
    private readonly BomHeaderService service;

    public BomMasterApplicationTests() => service = CreateService(out materials, out repository, out client);

    private async Task<Project[]> Family(int children, string category = "0301")
    {
        var root = await repository.CreateNumberedProjectAsync(new(
            Guid.Parse("70000000-0000-0000-0000-000000000001"), "P", 2,
            Guid.Parse("c0046500-0000-0000-0000-000000000001"), "装配线", null,
            new DateOnly(2026, 12, 28), 1, "admin", @"D:\PDM\Vault", @"D:\PDM\Release", category), default);
        if (children == 0) return [root];
        var rows = Enumerable.Range(1, children).Select(i => new CreateSubprojectItem($"工位 {i}", null, 1)).ToArray();
        return [root, .. await repository.CreateSubprojectsAsync(new(root.Id, rows), "admin", default)];
    }

    private Task<BomMasterApplicationResult> Apply(Project project, bool includeChildren = false) =>
        service.ApplyMasterAsync(project.Id, includeChildren, "admin", Admin, default);

    [Theory]
    [InlineData(BomKind.Standard, ProjectBomHeaderKind.Standard)]
    [InlineData(BomKind.NonStandard, ProjectBomHeaderKind.NonStandard)]
    [InlineData(BomKind.Electrical, ProjectBomHeaderKind.Electrical)]
    public async Task EmptyHierarchyQueuesOnlyOneMasterPerProjectAndLaterReleaseAddsOnlyItsCategory(
        BomKind kind, ProjectBomHeaderKind header)
    {
        var projects = await Family(3);
        var result = await Apply(projects[0], true);
        Assert.Equal(projects.Select(p => p.Id).Order(), result.Items.Select(i => i.ProjectId).Order());
        Assert.All(result.Items, item => Assert.Equal("Queued", item.Status));
        Assert.Equal(0, client.AuthenticationCount);
        Assert.Empty(await materials.ListSyncTasksAsync(default));

        var initial = await materials.ListMaterialCodeApplicationsAsync(null, null, default);
        Assert.Equal(4, initial.Count);
        foreach (var project in projects)
        {
            var request = Assert.Single(initial, app => app.ProjectId == project.Id);
            var binding = Assert.Single(await repository.ListProjectBomHeaderBindingsAsync(project.Id, default));
            Assert.Equal(Master, request.BomHeaderKind);
            Assert.Equal(Master, binding.Kind);
            Assert.Equal(binding.MaterialId, request.MaterialId);
            Assert.Null(request.BomItemId);
            Assert.Equal(MaterialCodeApplicationStatus.Pending, request.Status);
            var material = await materials.FindMaterialAsync(binding.MaterialId, default);
            Assert.Equal(project.BomItemCategoryCode, material!.CategoryCode);
            Assert.Equal(MaterialApprovalStatus.Draft, material.ApprovalStatus);
        }

        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        Assert.Equal(4, (await materials.ListSyncTasksAsync(default)).Count);
        var approved = await materials.ListMaterialCodeApplicationsAsync(null, MaterialCodeApplicationStatus.Approved, default);
        Assert.Equal(4, approved.Select(a => a.MaterialCode).Distinct().Count());
        Assert.All(approved, app => Assert.StartsWith(app.ProjectId == projects[0].Id ? "0301" : "0302", app.MaterialCode));
        Assert.All((await Apply(projects[0], true)).Items, row => Assert.Equal("Processing", row.Status));
        Assert.False(await service.ProcessAutomaticQueueAsync(default));

        var child = projects[1];
        await PermissionTestUsers.Revoke(repository, "Administrator", ApplyPermission);
        Assert.False(await AuthorizationPolicy.CanAsync(repository, child.Id, "admin", ApplyPermission, default));
        await ReleaseCategoryAsync(repository, child.Id, kind, "01010000123", TimeProvider.System);
        var release = await service.EnsureApplicationsAfterBomApprovalAsync(child.Id, header, "admin", default);
        Assert.Equal(1, release.GeneratedCount);
        Assert.Equal(0, (await service.EnsureApplicationsAfterBomApprovalAsync(child.Id, header, "admin", default)).GeneratedCount);
        var all = await materials.ListMaterialCodeApplicationsAsync(null, null, default);
        Assert.Equal(initial.Select(a => a.Id).Order(), all.Where(a => a.BomHeaderKind == Master).Select(a => a.Id).Order());
        var added = Assert.Single(all, a => a.BomHeaderKind != Master);
        Assert.Equal(child.Id, added.ProjectId);
        Assert.Equal(header, added.BomHeaderKind);
        Assert.Equal("0201", (await materials.FindMaterialAsync(added.MaterialId!.Value, default))!.CategoryCode);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        Assert.Equal(5, (await materials.ListSyncTasksAsync(default)).Count);
    }

    [Theory]
    [InlineData(ProjectBomHeaderKind.Standard)]
    [InlineData(ProjectBomHeaderKind.NonStandard)]
    [InlineData(ProjectBomHeaderKind.Electrical)]
    public async Task PublishedBomStillCreatesMissingAncestorsForSubmitterWithoutManualPermission(ProjectBomHeaderKind kind)
    {
        var projects = await Family(1);
        const string submitter = "engineer";
        Assert.False(await AuthorizationPolicy.CanAsync(repository, projects[1].Id, submitter, ApplyPermission, default));
        var released = await service.EnsureApplicationsAfterBomApprovalAsync(projects[1].Id, kind, submitter, default);
        Assert.Equal(3, released.GeneratedCount);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var approved = await materials.ListMaterialCodeApplicationsAsync(null, MaterialCodeApplicationStatus.Approved, default);
        Assert.Equal(3, approved.Count);
        Assert.Equal(projects.Select(p => p.Id).Order(), approved.Where(a => a.BomHeaderKind == Master).Select(a => a.ProjectId).Order());
        Assert.Equal(projects[1].Id, Assert.Single(approved, a => a.BomHeaderKind == kind).ProjectId);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task SingleRowNeverVisitsAncestorsOrSiblings(int index, bool includeChildren)
    {
        var projects = await Family(2);
        var selected = projects[index];
        var result = await Apply(selected, includeChildren);
        Assert.Equal(selected.Id, Assert.Single(result.Items).ProjectId);
        var request = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(null, null, default));
        Assert.Equal(selected.Id, request.ProjectId);
        Assert.Equal(Master, request.BomHeaderKind);
        foreach (var other in projects.Where(p => p.Id != selected.Id))
            Assert.Empty(await repository.ListProjectBomHeaderBindingsAsync(other.Id, default));
    }

    [Fact]
    public async Task ConcurrentBatchAndSingleRequestsReuseDraftsApplicationsAndTasks()
    {
        var projects = await Family(3);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 8).Select(async n =>
        {
            await start.Task;
            return n % 2 == 0 ? await Apply(projects[0], true) : await Apply(projects[1]);
        }).ToArray();
        start.SetResult();
        var results = await Task.WhenAll(attempts);
        var items = results.SelectMany(result => result.Items).ToArray();
        Assert.Equal(20, items.Length);
        Assert.Equal(4, items.Count(row => row.Status == "Queued"));
        Assert.All(items, row => Assert.True(row.Status is "Queued" or "Processing", row.Message));
        Assert.All((await Apply(projects[0], true)).Items, row => Assert.Equal("Processing", row.Status));
        Assert.Equal(4, (await materials.ListMaterialsAsync(null, null, true, 100, default)).Count);
        Assert.Equal(4, (await materials.ListMaterialCodeApplicationsAsync(null, null, default)).Count);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        Assert.False(await service.ProcessAutomaticQueueAsync(default));
        Assert.Equal(4, (await materials.ListSyncTasksAsync(default)).Count);
    }

    [Fact]
    public async Task QueuedMasterBecomesOfficialOnlyAfterItemReadbackWithoutUnpublishedBomWrite()
    {
        var project = Assert.Single(await Family(0, "0302"));
        var config = await materials.GetIntegrationConfigurationAsync(default);
        await materials.SaveIntegrationConfigurationAsync(config with { WriteEnabled = true }, default);
        Assert.Equal("Queued", Assert.Single((await Apply(project, true)).Items).Status);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var approved = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(null, MaterialCodeApplicationStatus.Approved, default));
        Assert.Null((await service.ListAsync(project.Id, "admin", Admin, default)).Single(h => h.Kind == Master).MaterialCode);

        var time = TimeProvider.System;
        var remote = new ApprovalAutomationClient();
        var protector = new TestProtector();
        var integration = new U9MaterialIntegrationService(materials, repository, protector, remote, time);
        var writer = new U9BomWriteService(materials, repository, remote, remote, protector, time);
        var bom = new ProjectBomU9SyncService(repository, materials, writer, time);
        var automation = new ApprovalU9AutomationService(materials, repository, integration, bom, time);
        var sync = new MaterialCodeSynchronizationService(materials, repository, null!, integration, automation, null!, time);
        var result = await sync.SynchronizeBomHeaderAsync(approved.Id, approved.SyncTaskId!.Value, "admin", default);
        Assert.True(result.Material.U9SyncConfirmed);
        Assert.Equal(1, remote.ItemWriteCount);
        Assert.Equal(0, remote.BomWriteCount);
        Assert.Equal(approved.MaterialCode, (await service.ListAsync(project.Id, "admin", Admin, default)).Single(h => h.Kind == Master).MaterialCode);
        Assert.Equal("Existing", Assert.Single((await Apply(project)).Items).Status);
        Assert.Single(await materials.ListSyncTasksAsync(default));
    }

    [Fact]
    public async Task ReadOnlyModeRetainsOneQueuedRequestAndResumesTheSameDraft()
    {
        var project = Assert.Single(await Family(0));
        client.WritesPaused = true;
        var first = await Apply(project);
        Assert.True(first.AutomaticProcessingPaused);
        Assert.Equal("Queued", Assert.Single(first.Items).Status);
        var pending = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        var headers = await service.ListAsync(project.Id, "admin", Admin, default);
        Assert.Equal("Paused", headers.Single(h => h.Kind == Master).AutomaticStatus);
        var repeated = await Apply(project);
        Assert.True(repeated.AutomaticProcessingPaused);
        Assert.Equal("Processing", Assert.Single(repeated.Items).Status);
        Assert.Equal(0, client.AuthenticationCount);
        Assert.Empty(await materials.ListSyncTasksAsync(default));
        Assert.Single(await materials.ListMaterialsAsync(null, null, true, 100, default));
        client.WritesPaused = false;
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var approved = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        Assert.Equal(pending.Id, approved.Id);
        Assert.Equal(pending.MaterialId, approved.MaterialId);
        Assert.Equal(MaterialCodeApplicationStatus.Approved, approved.Status);
        Assert.Equal(approved.SyncTaskId, Assert.Single(await materials.ListSyncTasksAsync(default)).Id);
    }

    [Fact]
    public async Task IncorrectBindingFailsAndDoesNotPreventOtherProjectsFromApplying()
    {
        var projects = await Family(2);
        var incorrect = await AddMaterial(materials, MaterialKind.Product, MaterialApprovalStatus.Approved,
            "0201", "02010000123", "02010000123", true);
        var retained = await repository.SaveProjectBomHeaderBindingAsync(projects[1].Id, Master, incorrect.Id, 0, "admin", default);
        var result = await Apply(projects[0], true);
        Assert.Equal("Failed", result.Items.Single(r => r.ProjectId == projects[1].Id).Status);
        Assert.Equal(retained, Assert.Single(await repository.ListProjectBomHeaderBindingsAsync(projects[1].Id, default)));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(projects[1].Id, null, default));
        Assert.Equal(2, result.Items.Count(r => r.Status == "Queued"));
        Assert.Equal(2, (await materials.ListMaterialCodeApplicationsAsync(null, null, default)).Count);
    }

    [Fact]
    public async Task InvalidProjectCategoryDoesNotFallbackToCollectionOrDevice()
    {
        var project = Assert.Single(await Family(0, "0201"));
        var item = Assert.Single((await Apply(project)).Items);
        Assert.Equal("Failed", item.Status);
        Assert.Contains("分类", item.Message);
        Assert.Empty(await repository.ListProjectBomHeaderBindingsAsync(project.Id, default));
        Assert.Empty(await materials.ListMaterialsAsync(null, null, true, 100, default));
    }

    [Fact]
    public async Task FailureRequiresExplicitRetryOfOriginalRequest()
    {
        var project = Assert.Single(await Family(0));
        client.ReferenceFailure = new TimeoutException("U9C 查询超时");
        await Apply(project);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var initial = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        client.ReferenceFailure = null;
        Assert.Equal("RetryRequired", Assert.Single((await Apply(project)).Items).Status);
        Assert.False(await service.ProcessAutomaticQueueAsync(default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
        await service.RetryAutomaticAsync(project.Id, Master, initial.Id, initial.RowVersion,
            "确认重试料号自动处理", "admin", Admin, default);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var current = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        Assert.Equal(initial.Id, current.Id);
        Assert.Equal(initial.MaterialId, current.MaterialId);
        Assert.Equal(current.SyncTaskId, Assert.Single(await materials.ListSyncTasksAsync(default)).Id);
    }

    [Fact]
    public async Task ReadingOrphanDraftsDoesNotApplyAndExplicitRequestReusesOnlyMaster()
    {
        var project = Assert.Single(await Family(0));
        foreach (var kind in Enum.GetValues<ProjectBomHeaderKind>())
        {
            var draft = await AddMaterial(materials, MaterialKind.Product, MaterialApprovalStatus.Draft,
                kind == Master ? "0301" : "0201", $"PDM-PENDING-{kind}");
            await repository.SaveProjectBomHeaderBindingAsync(project.Id, kind, draft.Id, 0, "admin", default);
        }
        var original = await repository.ListProjectBomHeaderBindingsAsync(project.Id, default);
        var list = await service.ListAsync(project.Id, "admin", Admin, default);
        var overview = Assert.Single(await service.ReadHierarchyAsync(project.Id, "admin", Admin, default));
        Assert.Null(overview.Error);
        Assert.Equal(4, list.Count);
        Assert.Equal(4, overview.Headers.Count);
        Assert.All(list.Concat(overview.Headers), row => Assert.Null(row.ApplicationId));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));

        Assert.Equal("Queued", Assert.Single((await Apply(project)).Items).Status);
        var request = Assert.Single(await materials.ListMaterialCodeApplicationsAsync(project.Id, null, default));
        Assert.Equal(Master, request.BomHeaderKind);
        Assert.Equal(original.Single(b => b.Kind == Master).MaterialId, request.MaterialId);
        Assert.Equal(original, await repository.ListProjectBomHeaderBindingsAsync(project.Id, default));
        Assert.Equal(4, (await materials.ListMaterialsAsync(null, null, true, 100, default)).Count);
    }

    [Theory]
    [InlineData(PermissionCodes.ProjectView)]
    [InlineData(PermissionCodes.ProjectContentView)]
    [InlineData(ProjectCenterPermissions.Write)]
    [InlineData("project.tab.bom.view")]
    [InlineData(ApplyPermission)]
    public async Task RevokingAnyRequiredPermissionBlocksDirectCallBeforeWriting(string revoked)
    {
        var projects = await Family(1);
        await PermissionTestUsers.Revoke(repository, "Administrator", revoked);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(projects[0], true));
        Assert.Empty(await materials.ListMaterialsAsync(null, null, true, 100, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(null, null, default));
    }

    [Fact]
    public async Task FamilyChecksEachProjectsGrants()
    {
        var projects = await Family(2);
        await PermissionTestUsers.Scope(repository, "Administrator", ApplyPermission, "current-designer");
        foreach (var project in projects.Take(2))
            await repository.SetChildProjectDesignersAsync(project.Id, ["admin"], "admin", default);
        var result = await Apply(projects[0], true);
        Assert.Equal(projects.Take(2).Select(p => p.Id).Order(), result.Items.Where(r => r.Status == "Queued").Select(r => r.ProjectId).Order());
        Assert.All(result.Items.Where(i => i.ProjectId == projects[2].Id), i => Assert.Equal("Skipped", i.Status));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Apply(projects[2]));
        Assert.Empty(await repository.ListProjectBomHeaderBindingsAsync(projects[2].Id, default));
        Assert.Equal(2, (await materials.ListMaterialCodeApplicationsAsync(null, null, default)).Count);
    }

    [Fact]
    public async Task OtherCompanyCannotRequestEvenWithAllRolePermissions()
    {
        var projects = await Family(1);
        await repository.CreateUserAsync(new(Guid.NewGuid(), "other-company", "外部测试", "unused", Admin, true, CompanyId: Guid.NewGuid()), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.ApplyMasterAsync(projects[0].Id, true, "other-company", Admin, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(null, null, default));
    }

    [Fact]
    public async Task FreshInstallAndUpgradeGrantOnlyAdministratorWithoutChangingPrerequisitesOrRestoringRevocations()
    {
        var entry = Assert.Single(RolePermissionCatalog.Permissions, item => item.Code == ApplyPermission);
        Assert.Equal("project", entry.Scope);
        Assert.True(entry.Sensitive);
        Assert.True(FunctionPermissionCatalog.RequiresExplicitGrant(entry.Code));
        Assert.Equal(new[] { PermissionCodes.ProjectView, PermissionCodes.ProjectContentView,
            ProjectCenterPermissions.Tab("bom"), ProjectCenterPermissions.Write }.Order(), entry.Dependencies.Order());
        var initial = await repository.GetAuthorizationSettingsAsync(default);
        var before = initial with
        {
            BomMasterApplyDefaultsApplied = false,
            Templates = initial.Templates.Select(t => t with
            {
                Grants = t.Grants.Where(g => g.Permission != ApplyPermission).ToArray()
            }).ToArray()
        };
        var upgraded = AuthorizationMigration.EnableBomMasterApplyDefaults(before);
        foreach (var settings in new[] { initial, upgraded })
        {
            Assert.True(settings.BomMasterApplyDefaultsApplied);
            var role = Assert.Single(settings.Templates, t => t.Grants.Any(g => g.Permission == ApplyPermission));
            Assert.Equal(nameof(UserRole.Administrator), role.RoleCode);
            var grant = Assert.Single(role.Grants, g => g.Permission == ApplyPermission);
            Assert.Equal("company", Assert.Single(grant.Scopes));
        }
        foreach (var template in before.Templates)
        {
            var after = upgraded.Templates.Single(t => t.Key == template.Key);
            Assert.Equal(template.Grants, after.Grants.Where(g => g.Permission != ApplyPermission));
        }
        var narrowed = new AuthorizationGrant(ApplyPermission, ["project-manager"]);
        var preconfigured = before with
        {
            Templates = before.Templates.Select(t => t.RoleCode == "ProjectManager"
                ? t with { Grants = [..t.Grants, narrowed] } : t).ToArray()
        };
        var retained = AuthorizationMigration.EnableBomMasterApplyDefaults(preconfigured)
            .Templates.Single(t => t.RoleCode == "ProjectManager");
        Assert.Equal(narrowed, Assert.Single(retained.Grants, g => g.Permission == ApplyPermission));
        var saved = await repository.SaveAuthorizationSettingsAsync(before, initial.Revision, default);
        var restored = System.Text.Json.JsonSerializer.Deserialize<AuthorizationSettings>(
            System.Text.Json.JsonSerializer.Serialize(saved))!;
        Assert.True(restored.BomMasterApplyDefaultsApplied);
        Assert.Same(restored, AuthorizationMigration.EnableBomMasterApplyDefaults(restored));
        Assert.DoesNotContain(restored.Templates.SelectMany(t => t.Grants), g => g.Permission == ApplyPermission);
    }

    [Theory]
    [InlineData("ProjectManager")]
    [InlineData("PlanningManager")]
    [InlineData("Administrator")]
    [InlineData("MechanicalManager")]
    [InlineData("TechnicalAssistant")]
    public async Task ApplicationAndMasterRetryNeedNoBomEditAndDoNotAuthorizeOtherActions(string roleCode)
    {
        var project = Assert.Single(await Family(0));
        var role = RolePermissionCatalog.Roles.Single(r => r.RoleCode == roleCode);
        const string actor = "master-applicant";
        await repository.CreateUserAsync(new(Guid.NewGuid(), actor, "一级料号申请人员", "unused", role.BaseRole, true,
            RoleCode: roleCode, CompanyId: project.OrganizationId), default);
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(AuthorizationPolicy.UpdateRole(settings, roleCode, [ApplyPermission]),
            settings.Revision, default);
        Assert.False(await AuthorizationPolicy.CanAsync(repository, project.Id, actor, PermissionCodes.BomEdit, default));
        var first = await service.ApplyMasterAsync(project.Id, false, actor, role.BaseRole, default);
        Assert.Equal("Queued", Assert.Single(first.Items).Status);
        client.ReferenceFailure = new TimeoutException("U9C 查询超时");
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        var row = Assert.Single(await service.ListAsync(project.Id, actor, role.BaseRole, default), h => h.Kind == Master);
        Assert.True(row.CanRetryAutomatic);
        var overview = Assert.Single(await service.ReadHierarchyAsync(project.Id, actor, role.BaseRole, default));
        Assert.True(overview.Headers.Single(h => h.Kind == Master).CanRetryAutomatic);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.GenerateHierarchyMaterialsAsync(project.Id, actor, role.BaseRole, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.BindMaterialAsync(project.Id, Master, row.MaterialId!.Value, row.RowVersion, actor, role.BaseRole, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RetryAutomaticAsync(project.Id,
            ProjectBomHeaderKind.Standard, row.ApplicationId!.Value, row.ApplicationRowVersion,
            "确认重试料号自动处理", actor, role.BaseRole, default));
        client.ReferenceFailure = null;
        var retried = await service.RetryAutomaticAsync(project.Id, Master, row.ApplicationId!.Value, row.ApplicationRowVersion,
            "确认重试料号自动处理", actor, role.BaseRole, default);
        Assert.Equal(row.ApplicationId, retried.ApplicationId);
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        Assert.Single(await materials.ListSyncTasksAsync(default));
    }

    [Fact]
    public async Task RevokedApplicationPermissionBlocksOriginalMasterRetryEvenWithBomEdit()
    {
        var project = Assert.Single(await Family(0));
        await Apply(project);
        client.ReferenceFailure = new TimeoutException("U9C 查询超时");
        Assert.True(await service.ProcessAutomaticQueueAsync(default));
        await PermissionTestUsers.Revoke(repository, "Administrator", ApplyPermission);
        Assert.True(await AuthorizationPolicy.CanAsync(repository, project.Id, "admin", PermissionCodes.BomEdit, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.GenerateHierarchyMaterialsAsync(project.Id, "admin", Admin, default));
        var row = (await service.ListAsync(project.Id, "admin", Admin, default)).Single(h => h.Kind == Master);
        Assert.False(row.CanRetryAutomatic);
        var overview = Assert.Single(await service.ReadHierarchyAsync(project.Id, "admin", Admin, default));
        Assert.False(overview.Headers.Single(h => h.Kind == Master).CanRetryAutomatic);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => service.RetryAutomaticAsync(project.Id, Master,
            row.ApplicationId!.Value, row.ApplicationRowVersion, "确认重试料号自动处理", "admin", Admin, default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
    }

    [Fact]
    public async Task EngineerIsAuthorizedOnlyAsDesignLeadForTheCurrentChildOrItsRoot()
    {
        var projects = await Family(2);
        const string actor = "engineer";
        var settings = await repository.GetAuthorizationSettingsAsync(default);
        await repository.SaveAuthorizationSettingsAsync(settings with
        {
            Templates = settings.Templates.Select(t => t.RoleCode == nameof(UserRole.Engineer)
                ? t with { Grants = [..t.Grants, new(ApplyPermission, [ProjectPermissionPositions.MainDesigner])] }
                : t).ToArray()
        }, settings.Revision, default);
        await repository.SetChildProjectDesignersAsync(projects[1].Id, [actor], "admin", default);
        Task<BomMasterApplicationResult> Request(Project project) =>
            service.ApplyMasterAsync(project.Id, true, actor, UserRole.Engineer, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Request(projects[1]));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(null, null, default));
        // 只把首个子项目的主设计交给该工程师，沿用批量申请实际使用的资源授权计算。
        var childLead = projects[1] with { DesignLead = actor, DesignLeads = [actor] };
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, projects.Select(p => p.Id).ToArray(),
            [projects[0], childLead, projects[2]], actor, default);
        Assert.True(grants[childLead.Id].Allows(ApplyPermission));
        Assert.False(grants[projects[0].Id].Allows(ApplyPermission));
        Assert.False(grants[projects[2].Id].Allows(ApplyPermission));

        await repository.SetMainProjectStaffingAsync(projects[0].Id, new("admin", [], [actor]), "admin", default);
        var batch = await Request(projects[0]);
        Assert.Equal(projects.Select(p => p.Id).Order(), batch.Items.Select(r => r.ProjectId).Order());
        Assert.All(batch.Items, item => Assert.Equal("Queued", item.Status));
        var unrelated = Assert.Single(await Family(0));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Request(unrelated));
    }
}
