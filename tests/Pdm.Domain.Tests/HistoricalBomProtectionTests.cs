using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class HistoricalBomProtectionTests : IDisposable
{
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private const UserRole Admin = UserRole.Administrator;
    private readonly InMemoryPdmRepository repo = BusinessTestRepository.Create(TimeProvider.System);
    private readonly InMemoryMaterialRepository materials;
    private readonly BomHeaderServiceTests.AvailableCodeClient source = new();
    private readonly BomHeaderServiceTests.ApprovalAutomationClient remote = new()
    {
        RootBom = new("02010007092", "02010007092", "机械外购件合集", "A1", "7", null, 0, 1, "001", null,
            DateTimeOffset.UtcNow, null, 2, 0, 0, "P701791", null, null, false, 0, 0,
            [new(10, "part-1", "01010000123", "气缸", null, 2, "001", null, 1, 0, true, null, null, null, null, 0, 0, false, false)])
    };
    private readonly BomHeaderServiceTests.TestProtector protector = new();
    private readonly Guid id = Guid.NewGuid();
    private readonly HistoricalBomService sync;
    private readonly HistoricalBomProtectionService guard;
    private readonly BomHeaderService headers;
    private readonly ProjectBomU9SyncService bom;
    private readonly U9BomWriteService writer;

    public HistoricalBomProtectionTests()
    {
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        var time = TimeProvider.System;
        materials = new(time, repo);
        sync = new(repo, materials, source, protector, time);
        guard = new(repo, materials, sync, source, remote, protector, time);
        headers = new(repo, materials, new(materials, repo, protector, source, time, historyProtection: guard),
            new(materials, repo, time), time, historyProtection: guard);
        writer = new(materials, repo, remote, remote, protector, time, guard);
        bom = new(repo, materials, writer, time, historyProtection: guard);
    }

    public void Dispose() => TenantContext.Clear();

    private async Task<Project[]> Seed(int children = 0)
    {
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
        var project = new Project(id, "P701791", "气检机", "admin", "V", "R", true)
            { OrganizationId = Company, RootProjectId = id, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] };
        var family = new[] { project }.Concat(Enumerable.Range(1, children).Select(n => project with
        {
            Id = Guid.NewGuid(), Code = $"{project.Code}-{n}", ParentProjectId = project.Id, ChildSequence = n
        })).ToArray();
        await repo.ImportHistoricalProjectsAsync(family, org, false, default);
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.example.test/U9", "01", "7", "pdm", "PDM", "protected:test-secret",
            U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin", DateTimeOffset.UtcNow,
            UnitCodeMappings:new Dictionary<string,string>()), default);
        return family;
    }

    private static U9ItemReference Item(string code, string name, string? itemId = null) =>
        new(itemId ?? code, code, name, "P701791", code[..4], U9UnitCode:"001")
        { CreationAttributes = new Dictionary<string,string?> { ["Effective.IsEffective"] = "true" } };
    private Task<HistoricalBomReviewRow[]> Review() => guard.ReviewAsync(new(Company,id), false, "admin", Admin, default);
    private Task<HistoricalBomReviewRow[]> Confirm(HistoricalBomReviewRow row) =>
        guard.ReviewAsync(new(Company,id,row.Kind,row.Stamp,true), true, "admin", Admin, default);
    private Task Generate() => headers.EnsureApplicationsAfterBomApprovalAsync(id, ProjectBomHeaderKind.Standard, "admin", default);
    private ReleasePackage Package() => new(Guid.NewGuid(), id, "RP-P701791", ReleasePackageState.Draft, null,
        "", "", [], DateTimeOffset.UtcNow, null, null) { Scope = ReleaseScope.StandardFormal };

    [Fact]
    public async Task MasterApplicationRecordsAbsenceAutomaticallyAndReusesTheRequest()
    {
        await Seed();
        source.WritesPaused = true;
        async Task<string> Apply() => Assert.Single((await headers.ApplyMasterAsync(id, true, "admin", Admin, default)).Items).Status;
        Assert.Equal("Queued", await Apply());
        Assert.Equal("Processing", await Apply());
        Assert.Equal(1, source.HistoryReadCount);
        Assert.Equal(ProjectBomHeaderKind.Master, Assert.Single(await materials.ListMaterialCodeApplicationsAsync(id, null, default)).BomHeaderKind);
        Assert.Contains("自动确认", Assert.Single(await repo.ListProjectAuditAsync(id, 100, default),
            audit => audit.Action == "bom.header.history.absent").Detail);
        Assert.Equal("Paused", (await headers.ListAsync(id, "admin", Admin, default)).Single(h => h.Kind == ProjectBomHeaderKind.Master).AutomaticStatus);
        source.WritesPaused = false;
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        Assert.Single(await materials.ListSyncTasksAsync(default));
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Fact]
    public async Task MasterApplicationLinksTheUniqueOldNumberEvenWithoutA1OrManualSyncAccess()
    {
        await Seed();
        await PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.HistoricalBomSync);
        source.WritesPaused = true;
        source.History = new([Item("03020004716", "气检机"), Item("02010007092", "机械外购件合集")], []);
        var result = Assert.Single((await headers.ApplyMasterAsync(id, false, "admin", Admin, default)).Items);
        Assert.Equal("Linked", result.Status);
        Assert.Contains("03020004716", result.Message);
        Assert.Equal("03020004716", (await headers.ListAsync(id, "admin", Admin, default)).Single(h => h.Kind == ProjectBomHeaderKind.Master).MaterialCode);
        Assert.Equal(ProjectBomHeaderKind.Master, Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default)).Kind);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
        Assert.Equal("Existing", Assert.Single((await headers.ApplyMasterAsync(id, false, "admin", Admin, default)).Items).Status);
        Assert.Equal(1, source.HistoryReadCount);
        Assert.Equal(ProjectBomU9SyncState.HistoricalReadOnly,
            (await bom.PreviewAsync(id, ProjectBomHeaderKind.Master, "admin", Admin, default)).State);
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Theory]
    [InlineData("duplicate", "NeedsReview")]
    [InlineData("wrong-category", "NeedsReview")]
    [InlineData("orphan", "NeedsReview")]
    [InlineData("timeout", "VerificationFailed")]
    public async Task AmbiguousOrUnavailableHistoryCannotCreateAnApplication(string scenario, string status)
    {
        await Seed();
        // 之前确认过无旧号也不能跳过本次复查。
        await Confirm((await Review()).Single(row => row.Kind == "Master"));
        source.BeforeHistoryRead = _ => scenario switch
        {
            "duplicate" => new([Item("03020004716", "气检机"), Item("03020004717", "气检机")], []),
            "wrong-category" => new([Item("03010004716", "气检机")], []),
            "orphan" => new([Item("02010007092", "机械外购件合集")], []),
            _ => throw new TimeoutException()
        };
        Assert.Equal(status, Assert.Single((await headers.ApplyMasterAsync(id, false, "admin", Admin, default)).Items).Status);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(20)]
    public async Task BatchLooksUpProjectCodesTogetherAndSeparatesTheOutcomes(int childCount)
    {
        var family = await Seed(childCount);
        source.WritesPaused = true;
        string conflictCode = family[1].Code;
        source.BeforeHistoryRead = keys =>
        {
            Assert.Equal(family.Select(p => p.Code).Order(), keys.Order());
            return new([
                Item("03020004716", "原设备"),
                Item("03020004717", "候选一") with { U9Specification = conflictCode },
                Item("03020004718", "候选二") with { U9Specification = conflictCode }
            ], []);
        };
        var result = await headers.ApplyMasterAsync(id, true, "admin", Admin, default);
        Assert.Equal(1, source.HistoryReadCount);
        Assert.Equal(childCount + 1, result.Items.Count);
        Assert.Equal("Linked", result.Items.Single(i => i.ProjectId == id).Status);
        Assert.Equal("NeedsReview", result.Items.Single(i => i.ProjectId == family[1].Id).Status);
        Assert.Equal(childCount - 1, result.Items.Count(i => i.Status == "Queued"));
        Assert.All(await materials.ListMaterialCodeApplicationsAsync(null, null, default),
            application => Assert.Equal(ProjectBomHeaderKind.Master, application.BomHeaderKind));
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(family[1].Id, default));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
    }

    [Fact]
    public async Task PermissionRemovedDuringU9ReadPreventsLinkingAndApplying()
    {
        var family = await Seed(2);
        source.BeforeHistoryRead = _ =>
        {
            PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.BomMasterApply).GetAwaiter().GetResult();
            return new([Item("03020004716", "原设备")], []);
        };
        var result = await headers.ApplyMasterAsync(id, true, "admin", Admin, default);
        Assert.All(result.Items, item => Assert.Equal("Skipped", item.Status));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(null, null, default));
        foreach (var project in family)
            Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(project.Id, default));
    }

    [Fact]
    public async Task OldHeadersCannotBeTakenOverOrRegeneratedEvenFromRetries()
    {
        await Seed();
        source.History = new([Item("03020004716", "气检机"), Item("02010007092", "机械外购件合集")],
            [new("03020004716", "1", "02010007092", true)]);
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        await Assert.ThrowsAsync<PdmRuleException>(() => headers.GenerateHierarchyMaterialsAsync(id, "admin", Admin, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => guard.CheckReleaseAsync(Package(), default));
        var match = Assert.Single(await sync.RunAsync(new(Company, [new(id)]), false, "admin", Admin, default));
        await sync.RunAsync(new(Company, [new(id, match.Stamp)]), true, "admin", Admin, default);
        var existing = await headers.ApplyMasterAsync(id, false, "admin", Admin, default);
        Assert.Equal("Existing", Assert.Single(existing.Items).Status);
        var diff = await Assert.ThrowsAsync<PdmRuleException>(() => guard.CheckReleaseAsync(Package(), default));
        Assert.Contains("差异 1 项", diff.Message);
        Assert.Contains("01010000123", diff.Message);
        var missing = (await Review()).Single(r => r.Kind == "Electrical");
        await Confirm(missing);
        foreach (var kind in new[] { ProjectBomHeaderKind.Master, ProjectBomHeaderKind.Standard })
        {
            var preview = await bom.PreviewAsync(id, kind, "admin", Admin, default);
            Assert.Equal(ProjectBomU9SyncState.HistoricalReadOnly, preview.State);
            Assert.Null(preview.WritePreview);
            Assert.Equal(ProjectBomU9AutomaticState.HistoricalReadOnly,
                (await bom.SynchronizeApprovedAsync(id, kind, "admin", default)).State);
            await Assert.ThrowsAsync<PdmRuleException>(() => bom.ExecuteAsync(id, kind, "", "", "admin", Admin, default));
        }
        await Assert.ThrowsAsync<U9BomReviewRequiredException>(() => writer.PreviewAsync(new(U9BomWriteOperation.Create,
            "03020004716", "A1", "001", 1, [new(10, "02010007092", 1, "001")]), "admin", Admin, default));
        Assert.Equal(0, remote.BomWriteCount);
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
    }

    [Fact]
    public async Task OrphanStaleUnauthorizedAndMixedConfirmationAreBlocked()
    {
        await Seed();
        var before = (await Review()).Single(r => r.Kind == "Master");
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            guard.ReviewAsync(new(Company, id, "Master", before.Stamp, true), true, "engineer", UserRole.Engineer, default));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            guard.ReviewAsync(new(Guid.NewGuid(), id), false, "admin", Admin, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => Confirm(before with { Kind = "Electrical" }));
        await Assert.ThrowsAsync<PdmConflictException>(() =>
            guard.ReviewAsync(new(Company, id, "Master", before.Stamp), true, "admin", Admin, default));
        source.History = new([Item("02010007092", "机械外购件合集")], []);
        await Assert.ThrowsAsync<PdmConflictException>(() => Confirm(before));
        Assert.All(await Review(), row => Assert.Equal("conflict", row.State));
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
    }

    [Fact]
    public async Task RevokingPermissionInvalidatesEvenAnAlreadyPreviewedConfirmation()
    {
        await Seed();
        var row = (await Review()).Single(r => r.Kind == "Master");
        var grants = await repo.GetAuthorizationSettingsAsync(default);
        await repo.SaveAuthorizationSettingsAsync(grants with
        {
            Templates = grants.Templates.Select(t => t with
            {
                Grants = t.Grants.Where(g => g.Permission != PermissionCodes.HistoricalBomSync).ToArray()
            }).ToArray()
        }, grants.Revision, default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Confirm(row));
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.DoesNotContain(await repo.ListProjectAuditAsync(id, 100, default), a => a.Action == "bom.header.history.absent");
    }

    [Fact]
    public async Task OnlyMissingCollectionCanBeGeneratedAndMasterRemainsReadOnly()
    {
        await Seed();
        source.History = new([Item("03020004716", "气检机"), Item("02010007092", "机械外购件合集"),
            Item("02010007489", "非标机加件合集")], [new("03020004716", "1", "02010007092", true),
            new("03020004716", "1", "02010007489", true)]);
        var match = Assert.Single(await sync.RunAsync(new(Company, [new(id)]), false, "admin", Admin, default));
        await sync.RunAsync(new(Company, [new(id, match.Stamp)]), true, "admin", Admin, default);
        var missing = Assert.Single(await Review(), r => r.State == "missing");
        Assert.Equal("Electrical", missing.Kind);
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            headers.EnsureApplicationsAfterBomApprovalAsync(id, ProjectBomHeaderKind.Electrical, "admin", default));
        await Confirm(missing);
        var result = await headers.EnsureApplicationsAfterBomApprovalAsync(id, ProjectBomHeaderKind.Electrical, "admin", default);
        Assert.Equal(1, result.GeneratedCount);
        Assert.Equal(ProjectBomHeaderKind.Electrical,
            Assert.Single(await materials.ListMaterialCodeApplicationsAsync(id, null, default)).BomHeaderKind);
        var preview = await bom.PreviewAsync(id, ProjectBomHeaderKind.Master, "admin", Admin, default);
        Assert.Equal(ProjectBomU9SyncState.HistoricalReadOnly, preview.State);
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Fact]
    public async Task EachKindRequiresProofAndOnlyOwnVerifiedHeadersCanCreateNewA1()
    {
        await Seed();
        var rows = await Review();
        await Confirm(rows.Single(r => r.Kind == "Master"));
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await Confirm(rows.Single(r => r.Kind == "Standard"));
        await guard.CheckReleaseAsync(Package(), default);
        await Generate();
        Assert.True(await headers.ProcessAutomaticQueueAsync(default));
        var approved = await materials.ListMaterialCodeApplicationsAsync(id, MaterialCodeApplicationStatus.Approved, default);
        Assert.Equal(2, approved.Count);
        foreach (var application in approved)
        {
            var integration = new U9MaterialIntegrationService(materials, repo, protector, new BomHeaderServiceTests.ApprovalAutomationClient(),
                TimeProvider.System, guard);
            var outcome = await integration.ExecuteApprovedTaskAsync(application.SyncTaskId!.Value, "admin", default);
            var item = outcome.Material;
            source.History = new([..source.History.Items, Item(item.MaterialCode, item.Name, item.U9ItemId)], []);
        }
        await Generate();
        var preview = await bom.PreviewAsync(id, ProjectBomHeaderKind.Master, "admin", Admin, default);
        Assert.Equal(ProjectBomU9SyncState.CreateRequired, preview.State);
        await bom.ExecuteAsync(id, ProjectBomHeaderKind.Master, preview.WritePreview!.RequestSha256,
            preview.WritePreview.RequiredConfirmation, "admin", Admin, default);
        Assert.Equal(1, remote.BomWriteCount);
        source.History = new([..source.History.Items, Item("03020004716", "另一个主件")], []);
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        Assert.Equal(2, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
    }
}
