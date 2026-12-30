using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class HistoricalBomProtectionTests : IDisposable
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
    private readonly ITestOutputHelper output;

    public HistoricalBomProtectionTests(ITestOutputHelper output)
    {
        this.output = output;
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        var time = TimeProvider.System;
        materials = new(time, repo);
        sync = new(repo, materials, source, protector, time);
        guard = new(repo, materials, sync, source, protector, time);
        headers = new(repo, materials, new(materials, repo, protector, source, time, historyProtection: guard),
            new(materials, repo, time), time, historyProtection: guard);
        writer = new(materials, repo, remote, remote, protector, time, guard);
        bom = new(repo, materials, writer, time, historyProtection: guard);
    }

    public void Dispose() => TenantContext.Clear();

    private async Task<Project[]> Seed(int children = 0, string code = "P701791")
    {
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
        var project = new Project(id, code, "气检机", "admin", "V", "R", true)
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
    public async Task ElectricalLongLeadDoesNotRequireLinkingTheNonStandardBom()
    {
        await Seed(code: "P702245");
        U9ItemReference Old(string code, string name) => Item(code, name) with { U9Specification = "P702245" };
        source.History = new([Old("03020004716", "设备"), Old("02010007489", "非标机加件合集")],
            [new("03020004716", "1", "02010007489", true)]);
        await headers.ApplyMasterAsync(id, false, "admin", Admin, default);
        var package = Package() with { Scope = ReleaseScope.ElectricalLongLead };
        await guard.CheckReleaseAsync(package, default);
        Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
        var result = await headers.EnsureApplicationsAfterBomApprovalAsync(id, ProjectBomHeaderKind.Electrical, "admin", default);
        Assert.Equal(1, result.GeneratedCount);
        Assert.Equal(ProjectBomHeaderKind.Electrical,
            Assert.Single(await materials.ListMaterialCodeApplicationsAsync(id, null, default)).BomHeaderKind);
        Assert.DoesNotContain(await repo.ListProjectBomHeaderBindingsAsync(id, default), l => l.Kind == ProjectBomHeaderKind.NonStandard);
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Theory]
    [InlineData(ReleaseScope.StandardFormal, ProjectBomHeaderKind.Standard)]
    [InlineData(ReleaseScope.StandardLongLead, ProjectBomHeaderKind.Standard)]
    [InlineData(ReleaseScope.StandardSupplement, ProjectBomHeaderKind.Standard)]
    [InlineData(ReleaseScope.NonStandardWithDrawing, ProjectBomHeaderKind.NonStandard)]
    [InlineData(ReleaseScope.NonStandardLongLead, ProjectBomHeaderKind.NonStandard)]
    [InlineData(ReleaseScope.NonStandardSupplement, ProjectBomHeaderKind.NonStandard)]
    [InlineData(ReleaseScope.ElectricalFormal, ProjectBomHeaderKind.Electrical)]
    [InlineData(ReleaseScope.ElectricalLongLead, ProjectBomHeaderKind.Electrical)]
    [InlineData(ReleaseScope.ElectricalSupplement, ProjectBomHeaderKind.Electrical)]
    public async Task OnlyApprovedScopeLinksEvenWithDuplicateOrInactiveUnrelatedCollections(ReleaseScope scope, ProjectBomHeaderKind kind)
    {
        await Seed();
        var other = kind == ProjectBomHeaderKind.Standard ? "非标件BOM" : "标准件BOM";
        source.History = new([Item("03020004716", "设备"), Item("02010007092", kind switch
            {
                ProjectBomHeaderKind.Standard => "标准件BOM", ProjectBomHeaderKind.NonStandard => "非标件BOM", _ => "电气件BOM"
            }),
            Item("02010007489", other), Item("02010007490", other) with { U9UnitCode = null }],
            [new("03020004716", "1", "02010007092", true), new("03020004716", "1", "02010007489", true)]);
        await PermissionTestUsers.Revoke(repo, "Administrator", PermissionCodes.HistoricalBomSync);
        var package = Package() with { Scope = scope };
        await guard.CheckReleaseAsync(package, default);
        await guard.CheckReleaseAsync(package, default);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
        Assert.DoesNotContain(await repo.ListProjectAuditAsync(id, 100, default), a => a.Action.StartsWith("bom.header.history."));
        var result = await headers.EnsureApplicationsAfterBomApprovalAsync(id, kind, "admin", default);
        Assert.Equal(0, result.GeneratedCount);
        Assert.Equal(2, result.ExistingCount);
        var links = await repo.ListProjectBomHeaderBindingsAsync(id, default);
        Assert.Equal(new[] { ProjectBomHeaderKind.Master, kind }.Order(), links.Select(l => l.Kind).Order());
        await guard.CheckReleaseAsync(package, default);
        var integration = new U9MaterialIntegrationService(materials, repo, protector, remote, TimeProvider.System, guard);
        var automation = new ApprovalU9AutomationService(materials, repo, integration, bom, TimeProvider.System);
        var outcome = await automation.ContinueAfterReleaseAsync(id, "admin", [kind], default);
        Assert.Equal(2, outcome.Boms.Count);
        Assert.All(outcome.Boms, item => Assert.Equal(ProjectBomU9AutomaticState.HistoricalReadOnly, item.State));
        Assert.Empty(await materials.ListSyncTasksAsync(default));
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Theory]
    [InlineData("master")]
    [InlineData("collection")]
    [InlineData("disabled")]
    [InlineData("unattached")]
    [InlineData("offline")]
    [InlineData("unknown")]
    public async Task RelevantConflictsOrIncompleteLookupCannotCreateOrLinkAnything(string scenario)
    {
        await Seed();
        await guard.CheckReleaseAsync(Package(), default);
        var master = Item("03020004716", "设备");
        var current = Item("02010007092", "标准件BOM");
        source.BeforeHistoryRead = _ => scenario switch
        {
            "offline" => throw new TimeoutException(),
            "master" => new([master, Item("03020004717", "另一个设备")], []),
            "collection" => new([master, current, Item("02010007489", "机械外购件合集")],
                [new("03020004716", "1", "02010007092", true), new("03020004716", "1", "02010007489", true)]),
            "unattached" => new([master, current], [new("03020004716", "1", "01000000000", true)]),
            "unknown" => new([master, Item("02010007092", "用途待查")], [new("03020004716", "1", "02010007092", true)]),
            _ => new([master, current with { CreationAttributes = new Dictionary<string,string?> { ["Effective.IsEffective"] = "false" } }],
                [new("03020004716", "1", "02010007092", true)])
        };
        await Assert.ThrowsAsync<PdmRuleException>(() => guard.CheckReleaseAsync(Package(), default));
        await Assert.ThrowsAsync<PdmRuleException>(Generate);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
        Assert.DoesNotContain(await repo.ListProjectAuditAsync(id, 100, default), a => a.Action.StartsWith("bom.header.history."));
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Fact]
    public async Task ChildUsesOnlyParentMasterAndActualOutsidePurchaseKinds()
    {
        var child = (await Seed(1))[1];
        source.History = new([Item("03020004716", "总装"), Item("02010007092", "用途待查"),
            Item("02010007489", "非标件BOM") with { U9Specification = child.Code },
            Item("02010007490", "非标机加件合集") with { U9Specification = child.Code }], []);
        BomItem Line(BomKind kind) => new(Guid.NewGuid(), child.Id, kind, 1, "01000000001", "测试", 1, "个", null, null, "1", true);
        var package = Package() with { ProjectId = child.Id, Scope = ReleaseScope.PlannedOutsidePurchase,
            StandardBomSnapshot = [Line(BomKind.Standard)], ElectricalBomSnapshot = [Line(BomKind.Electrical)] };
        await guard.CheckReleaseAsync(package with { Scope = ReleaseScope.ElectricalDrawing }, default);
        Assert.Equal(0, source.HistoryReadCount);
        await guard.CheckReleaseAsync(package, default);
        Assert.Equal(1, source.HistoryReadCount);
        await Assert.ThrowsAsync<PdmRuleException>(() => guard.CheckReleaseAsync(package with { Scope = ReleaseScope.LegacyCombined }, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => guard.CheckReleaseAsync(Package(), default));
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await repo.CreateReleasePackageAsync(package with { State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow, PublishedPath = "qa" }, default);
        await headers.RecoverPublishedApplicationsAsync(default);
        Assert.Equal(ProjectBomHeaderKind.Master, Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default)).Kind);
        Assert.Equal(3, (await repo.ListProjectBomHeaderBindingsAsync(child.Id, default)).Count);
        Assert.DoesNotContain(await materials.ListMaterialCodeApplicationsAsync(child.Id, null, default),
            a => a.BomHeaderKind == ProjectBomHeaderKind.NonStandard);
        Assert.Equal(0, remote.BomWriteCount);
    }

    [Fact]
    public async Task OldHeadersCannotBeTakenOverOrRegeneratedEvenFromRetries()
    {
        await Seed();
        source.History = new([Item("03020004716", "气检机"), Item("02010007092", "机械外购件合集")],
            [new("03020004716", "1", "02010007092", true)]);
        await Assert.ThrowsAsync<PdmRuleException>(() => headers.GenerateHierarchyMaterialsAsync(id, "admin", Admin, default));
        await guard.CheckReleaseAsync(Package(), default);
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await repo.CreateReleasePackageAsync(Package() with { State = ReleasePackageState.Published, PublishedAt = DateTimeOffset.UtcNow, PublishedPath = "qa" }, default);
        await Task.WhenAll(Generate(), Generate());
        Assert.Equal(2, (await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count);
        Assert.Equal(2, (await repo.ListProjectAuditAsync(id, 100, default)).Count(a => a.Action == "bom.header.history.sync"));
        var existing = await headers.ApplyMasterAsync(id, false, "admin", Admin, default);
        Assert.Equal("Existing", Assert.Single(existing.Items).Status);
        await guard.CheckReleaseAsync(Package(), default);
        await headers.RecoverPublishedApplicationsAsync(default);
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
        await Assert.ThrowsAsync<UnauthorizedAccessException>(Review);
        await guard.CheckReleaseAsync(Package(), default);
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
        await guard.CheckReleaseAsync(Package() with { Scope = ReleaseScope.ElectricalSupplement }, default);
        Assert.DoesNotContain(await repo.ListProjectAuditAsync(id, 100, default), a => a.Action == "bom.header.history.absent");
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
        await Assert.ThrowsAsync<PdmRuleException>(() => headers.GenerateHierarchyMaterialsAsync(id, "admin", Admin, default));
        Assert.Empty(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        await guard.CheckReleaseAsync(Package(), default);
        await Generate();
        Assert.Equal(2, (await repo.ListProjectAuditAsync(id, 100, default)).Count(a => a.Action == "bom.header.history.absent"));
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
