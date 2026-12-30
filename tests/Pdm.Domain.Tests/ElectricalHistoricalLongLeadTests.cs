using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

[Collection("BomHeader automatic queue")]
public sealed class ElectricalHistoricalLongLeadTests(ITestOutputHelper output)
{
    private static readonly Guid Company = Guid.Parse("70000000-0000-0000-0000-000000000001");
    private const string ProjectCode = "P702245", Master = "03020004716", Electrical = "02010007092", Other = "02010007489";
    private const string Author = "electrical-author", Lead = "electrical-lead";
    private const ProjectBomHeaderKind Kind = ProjectBomHeaderKind.Electrical;

    [Fact]
    public async Task P702245_ProjectElectricalFormalAndSupplementWithoutCadPreserveApprovalAndCredit()
    {
        var folder = Directory.CreateTempSubdirectory("P702245-project-release-");
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        try
        {
            await VerifyIndependentReleaseAsync(folder.FullName);
        }
        finally
        {
            TenantContext.Clear();
            folder.Delete(recursive: true);
        }
    }

    private async Task VerifyIndependentReleaseAsync(string root)
    {
        var time = TimeProvider.System;
        var repo = BusinessTestRepository.Create(time);
        var id = Guid.NewGuid();
        var project = new Project(id, ProjectCode, "电气件独立发布模拟", "admin", Path.Combine(root, "vault"), Path.Combine(root, "release"), true)
        {
            RootProjectId = id, OrganizationId = Company, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"]
        };
        var organization = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
        await repo.ImportHistoricalProjectsAsync([project], organization, false, default);
        await PrepareApprovalAsync(repo, id);
        var rows = Enumerable.Range(1, 47).Select(n => new BomItem(Guid.NewGuid(), id, BomKind.Electrical, n,
            $"0101{n:0000000}", $"模拟电气件{n}", n <= 39 ? 2 : 1, "个", null, $"EL-{n:000}", "V1", true)
            { Brand = "模拟品牌", Source = "Manual" }).ToArray();
        await repo.ReplaceBomAsync(id, BomKind.Electrical, rows, default);
        var workflow = new PdmWorkflowService(repo, null!, new AtomicReleasePackagePublisher(time, null!, repo), time);
        var allRows = rows.Select(row => row.Id).ToArray();
        var changedRow = rows[0];
        var changedIds = new[] { changedRow.Id };

        Task<ReleasePackage> Create(ReleaseScope scope, Guid[] ids, string reason = "", Guid? assembly = null,
            IReadOnlyDictionary<Guid, decimal>? quantities = null, string actor = Author) =>
            workflow.CreateScopedReleasePackageAsync(id, null, "", "", reason, "", null, scope, ids, actor,
                actor == Author ? UserRole.Engineer : UserRole.Approver, default, quantities, rootDocumentId: assembly);

        async Task<ReleasePackage> Submit(Guid packageId)
        {
            var submitted = await workflow.SubmitReleasePackageAsync(packageId, Author, UserRole.Engineer, default);
            Assert.Equal(ReleasePackageState.Approval, submitted.State);
            Assert.Collection(submitted.ApprovalTasks,
                step => { Assert.Equal(Author, step.DecisionBy); Assert.Equal(ApprovalDecision.Approved, step.Decision); },
                step => { Assert.Equal(Lead, Assert.Single(step.Participants!.Members)); Assert.Null(step.Decision); });
            return submitted;
        }

        async Task<ReleasePackage> Finalize(ReleasePackage submitted)
        {
            await workflow.DecideAsync(submitted.ApprovalTasks[1].Id, Lead, UserRole.Approver, ApprovalDecision.Approved,
                "模拟核对通过", default, publishImmediately: true, electricalOnly: true);
            var published = (await repo.FindReleasePackageAsync(submitted.Id, default))!;
            Assert.Equal(ReleasePackageState.Published, published.State);
            Assert.Equal(Lead, published.ApprovalTasks[1].DecisionBy);
            Assert.Null(published.ReferenceSnapshotId);
            Assert.Null(published.RootDocumentId);
            Assert.Empty(published.VersionBindings!);
            Assert.False(published.LocksDocuments);
            return published;
        }

        var assemblyError = await Assert.ThrowsAsync<PdmRuleException>(() =>
            Create(ReleaseScope.ElectricalFormal, allRows, assembly: Guid.NewGuid()));
        Assert.Contains("所选装配体尚未完整存档", assemblyError.Message);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Create(ReleaseScope.ElectricalFormal, allRows, actor: Lead));
        Assert.Empty(await repo.ListReleasePackagesAsync(id, default));
        Assert.Null(await repo.GetLatestReferenceSnapshotAsync(id, default));

        var early = await Finalize(await Submit((await Create(ReleaseScope.ElectricalLongLead, changedIds,
            quantities: new Dictionary<Guid, decimal> { [changedRow.Id] = 1 })).Id));
        Assert.Equal(1m, Assert.Single(early.ElectricalBomSnapshot).Quantity);

        var watch = Stopwatch.StartNew();
        var draft = await Create(ReleaseScope.ElectricalFormal, allRows);
        var createMs = watch.Elapsed.TotalMilliseconds;
        Assert.Null(draft.ReferenceSnapshotId);
        Assert.Equal(86m, draft.ElectricalBomSnapshot.Sum(row => row.Quantity));
        await Submit(draft.Id);
        var withdraw = await workflow.WithdrawReleasePackageAsync(draft.Id, Author, UserRole.Engineer, "模拟复核", default);
        Assert.Equal(ReleasePackageState.Draft, withdraw.State);
        var updated = await workflow.UpdateReleasePackageDraftAsync(draft.Id, "", allRows, null, Author, UserRole.Engineer, default);
        Assert.Null(updated.ReferenceSnapshotId);
        var formal = await Finalize(await Submit(draft.Id));
        var formalMs = watch.Elapsed.TotalMilliseconds;
        Assert.NotNull(formal.ElectricalBomVersionId);
        Assert.False(formal.CreatesManufacturingBaseline);
        Assert.Equal(BomVersionState.Released, (await repo.FindBomVersionAsync(id, formal.ElectricalBomVersionId.Value, default))!.State);
        var history = await repo.ListReleasePackagesAsync(id, default);
        var formalDemand = BomReleaseAggregation.BuildForHistory(formal, history).PurchaseDemand;
        Assert.Equal(85m, formalDemand.Sum(row => row.Quantity));
        Assert.Equal(1m, Assert.Single(formalDemand, row => row.MaterialCode == changedRow.DrawingNumber).Quantity);

        rows[0] = changedRow with { Quantity = 3 };
        await repo.ReplaceBomAsync(id, BomKind.Electrical, rows, default);
        const string changeReason = "设计问题 / 设计变更";
        watch.Restart();
        var supplementDraft = await Create(ReleaseScope.ElectricalSupplement, changedIds, changeReason);
        await workflow.UpdateReleasePackageDraftAsync(supplementDraft.Id, changeReason, changedIds, null, Author, UserRole.Engineer, default);
        var supplement = await Finalize(await Submit(supplementDraft.Id));
        var supplementMs = watch.Elapsed.TotalMilliseconds;
        history = await repo.ListReleasePackagesAsync(id, default);
        Assert.Equal(3, history.Count);
        Assert.Equal(87m, supplement.ElectricalBomSnapshot.Sum(row => row.Quantity));
        var increment = Assert.Single(BomReleaseAggregation.BuildForHistory(supplement, history).PurchaseDemand);
        Assert.Equal(changedRow.DrawingNumber, increment.MaterialCode);
        Assert.Equal(1m, increment.Quantity);
        Assert.Equal(86m, (await repo.FindReleasePackageAsync(formal.Id, default))!.ElectricalBomSnapshot.Sum(row => row.Quantity));
        Assert.Null(await repo.GetLatestReferenceSnapshotAsync(id, default));

        var workbook = Assert.Single(Directory.EnumerateFiles(formal.PublishedPath!, "electrical-bom.xlsx", SearchOption.AllDirectories));
        var size = new FileInfo(workbook).Length;
        output.WriteLine($"P702245: 47 行，长交期 1，正式 86 抵扣后下发 85，撤回重提通过，增补 87 净增 1，Excel {size} 字节。");
        output.WriteLine($"建草稿 {createMs:F2} ms，正式全流程（含撤回重提）{formalMs:F2} ms，增补 {supplementMs:F2} ms。");
    }

    [Fact]
    public async Task LongLeadFinalApprovalLinksHistoricalElectricalBomAndWaitsForOfficialPartsBeforeWriting()
    {
        var folder = Directory.CreateTempSubdirectory("P702245-");
        TenantContext.Set(new(Guid.NewGuid(), Company, Company, "admin", "Administrator", false, new HashSet<string>()));
        try
        {
            await RunAsync(folder.FullName);
        }
        finally
        {
            TenantContext.Clear();
            folder.Delete(recursive: true);
        }
    }

    private async Task RunAsync(string root)
    {
        var time = TimeProvider.System;
        var repo = BusinessTestRepository.Create(time);
        var materials = new InMemoryMaterialRepository(time, repo);
        var project = new Project(Guid.NewGuid(), ProjectCode, "电气长交期模拟", "admin",
            Path.Combine(root, "vault"), Path.Combine(root, "release"), true)
            { OrganizationId = Company, BomItemCategoryCode = "0302", ResponsibleUsers = ["admin"] };
        var id = project.Id;
        var org = (await ((IPdmRepository)repo).ListActiveProjectOrganizationsAsync(default)).Single(o => o.Id == Company);
        await repo.ImportHistoricalProjectsAsync([project with { RootProjectId = id }], org, false, default);
        await PrepareApprovalAsync(repo, id);
        var rows = Enumerable.Range(1, 47).Select(n =>
            new BomItem(Guid.NewGuid(), id, BomKind.Electrical, n, $"0101{n:0000000}", $"模拟电气件{n}", n % 3 + 1,
                "个", null, $"EL-{n:000}", "V1", true) { Brand = "模拟品牌" }).ToArray();
        await repo.ReplaceBomAsync(id, BomKind.Electrical, rows, default);
        var protector = new BomHeaderServiceTests.TestProtector();
        await materials.SaveIntegrationConfigurationAsync(new("http://u9.invalid/U9", "01", "7", "pdm", "PDM",
            protector.Protect("test"), U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, true, "admin",
            time.GetUtcNow(), UnitCodeMappings: new Dictionary<string, string>()), default);
        var u9 = new SimulatedU9();
        var before = await u9.ReadElectricalAsync();
        var guard = new HistoricalBomProtectionService(repo, materials, new(repo, materials, u9, protector, time), u9, protector, time);
        var integration = new U9MaterialIntegrationService(materials, repo, protector, u9, time, historyProtection: guard);
        var materialService = new MaterialService(materials, repo, protector, u9, time, historyProtection: guard);
        var headers = new BomHeaderService(repo, materials, materialService, new(materials, repo, time), time, historyProtection: guard);
        var sync = new ProjectBomU9SyncService(repo, materials, new(materials, repo, u9, u9.Reader, protector, time, guard),
            time, historyProtection: guard);
        var automation = new ApprovalU9AutomationService(materials, repo, integration, sync, time);
        var workflow = new PdmWorkflowService(repo, null!, new AtomicReleasePackagePublisher(time), time,
            automation, headers, materials, new MaterialRelationService(new InMemoryMaterialRelationRepository(), materials, repo, time),
            materialService: materialService, historyProtection: guard);

        var master = await headers.ApplyMasterAsync(id, false, "admin", UserRole.Administrator, default);
        Assert.Equal("Linked", Assert.Single(master.Items).Status);
        var original = Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default));
        Assert.Equal(ProjectBomHeaderKind.Master, original.Kind);
        Assert.Equal(Master, (await materials.FindMaterialAsync(original.MaterialId, default))!.MaterialCode);

        async Task CheckNoWritesAsync(string stage)
        {
            Assert.Empty(await materials.ListMaterialCodeApplicationsAsync(id, null, default));
            Assert.Empty(await materials.ListSyncTasksAsync(default));
            Assert.Empty(u9.Attempts);
            Assert.Equal(before, await u9.ReadElectricalAsync());
            output.WriteLine($"{stage}: bindings={(await repo.ListProjectBomHeaderBindingsAsync(id, default)).Count}, applications=0, queued=0, U9 writes=0, A1 unchanged, history reads={u9.Reads}");
        }

        var watch = Stopwatch.StartNew();
        var draft = await workflow.CreateScopedReleasePackageAsync(id, null, "", "", "前期下发", "", null,
            ReleaseScope.ElectricalLongLead, rows.Select(x => x.Id).ToArray(), Author, UserRole.Engineer, default);
        watch.Stop();
        var draftMs = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(ReleasePackageState.Draft, draft.State);
        Assert.Equal(47, draft.SelectedBomItemIds.Count);
        Assert.Equal(original, Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default)));
        await CheckNoWritesAsync("draft");

        watch.Restart();
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, Author, UserRole.Engineer, default);
        watch.Stop();
        var submitMs = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(ReleasePackageState.Approval, submitted.State);
        Assert.Equal(2, submitted.ApprovalTasks.Count);
        var self = submitted.ApprovalTasks[0];
        Assert.Equal(Author, self.DecisionBy);
        Assert.Equal(ApprovalDecision.Approved, self.Decision);
        var final = submitted.ApprovalTasks[1];
        Assert.Equal(Lead, Assert.Single(final.Participants!.Members));
        Assert.Null(final.Decision);
        Assert.Equal(original, Assert.Single(await repo.ListProjectBomHeaderBindingsAsync(id, default)));
        await CheckNoWritesAsync("self approved, manager pending");

        watch.Restart();
        await workflow.DecideAsync(final.Id, Lead, UserRole.Approver, ApprovalDecision.Approved, "模拟核对通过", default,
            publishImmediately: true, electricalOnly: true);
        watch.Stop();
        var publishMs = watch.Elapsed.TotalMilliseconds;
        var published = (await repo.FindReleasePackageAsync(draft.Id, default))!;
        var audit = await repo.ListAuditAsync("admin", UserRole.Administrator, 100, default);
        foreach (var entry in audit.Where(a => a.EntityId == draft.Id.ToString() || a.Action.StartsWith("bom.header.history.")))
            output.WriteLine($"{entry.Action} {entry.Detail}");
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.True(published.EnablesHistoricalBomSync);
        Assert.Equal(ReleaseScope.ElectricalLongLead, published.Scope);
        Assert.Empty(published.StandardBomSnapshot);
        Assert.Empty(published.NonStandardBomSnapshot);
        Assert.NotNull(published.PublishedAt);
        Assert.Equal(Lead, published.ApprovalTasks[1].DecisionBy);
        Assert.All(published.ApprovalTasks, step => Assert.Equal(ApprovalDecision.Approved, step.Decision));
        Assert.Equal(rows.Select(r => (r.DrawingNumber, r.Quantity)).Order(), published.ElectricalBomSnapshot.Select(r => (r.DrawingNumber, r.Quantity)).Order());
        Assert.Contains(audit, a => a.EntityId == draft.Id.ToString() && a.Action == "bom.header.application.auto-trigger");
        Assert.Contains(audit, a => a.EntityId == draft.Id.ToString() && a.Action == "u9.bom-approval-automation" && a.Detail.Contains("缺料号"));
        Assert.DoesNotContain(audit, a => a.Action.EndsWith("-failed") || a.Action == "bom.header.history.absent");
        var links = await repo.ListProjectBomHeaderBindingsAsync(id, default);
        Assert.Equal(2, links.Count);
        Assert.Contains(original, links);
        var binding = Assert.Single(links, b => b.Kind == Kind);
        var material = (await materials.FindMaterialAsync(binding.MaterialId, default))!;
        Assert.Equal(Electrical, material.MaterialCode);
        Assert.Equal(Electrical, material.U9ItemCode);
        Assert.Equal("old-" + Electrical, material.U9ItemId);
        Assert.Equal(MaterialDataSource.U9C, material.SourceSystem);
        Assert.True(material.U9SyncConfirmed);
        await CheckNoWritesAsync("published");
        Assert.NotNull(published.PublishedPath);
        var file = Assert.Single(Directory.EnumerateFiles(published.PublishedPath, "*.xlsx", SearchOption.AllDirectories));
        using (var stream = File.OpenRead(file))
        {
            var reopened = BomWorkbook.Read(stream);
            Assert.Equal(rows.Select(r => (r.DrawingNumber, r.Quantity)).Order(), reopened.Select(r => (r.DrawingNumber, r.Quantity)).Order());
            output.WriteLine($"{published.Number}: {published.State}, {material.MaterialCode} {material.U9ItemId}, workbook {stream.Length} B, {reopened.Count} items");
        }

        foreach (var item in rows)
            await BomHeaderServiceTests.AddMaterial(materials, MaterialKind.Electrical, MaterialApprovalStatus.Approved,
                "0101", item.DrawingNumber, item.DrawingNumber, true);
        u9.AllowBomUpdates = true;
        var preview = await sync.PreviewAsync(id, Kind, "admin", UserRole.Administrator, default);
        Assert.Equal(ProjectBomU9SyncState.ModifyRequired, preview.State);
        Assert.Equal(47, preview.WritePreview!.AddedComponentCount);
        Assert.Equal(Electrical, preview.ItemCode);
        var oldLine = Assert.Single(u9.Reader.RootBom!.Components);

        watch.Restart();
        var retry = await workflow.RetryLongLeadU9Async(draft.Id, "admin", UserRole.Administrator, default);
        var retryMs = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(0, retry.HeaderApplications.GeneratedCount);
        Assert.Equal(0, retry.HeaderApplications.QueuedApprovalCount);
        Assert.Equal(2, retry.HeaderApplications.ExistingCount);
        Assert.Equal(ApprovalU9AutomationStage.Completed, retry.Automation.Stage);
        Assert.Equal(new[] { ProjectBomHeaderKind.Master, Kind }.Order(), retry.Automation.Boms.Select(b => b.Kind).Order());
        Assert.Equal(ProjectBomU9AutomaticState.HistoricalReadOnly, retry.Automation.Boms.Single(b => b.Kind == ProjectBomHeaderKind.Master).State);
        Assert.Equal(ProjectBomU9AutomaticState.Modified, retry.Automation.Boms.Single(b => b.Kind == Kind).State);
        await headers.RecoverPublishedApplicationsAsync(default);
        watch.Stop();
        output.WriteLine($"ms draft={draftMs:F2}, submit={submitMs:F2}, approve+publish={publishMs:F2}, total={draftMs+submitMs+publishMs:F2}, retry={retryMs:F2}, recovery={watch.Elapsed.TotalMilliseconds-retryMs:F2}");
        Assert.Equal(links.OrderBy(b => b.Kind), (await repo.ListProjectBomHeaderBindingsAsync(id, default)).OrderBy(b => b.Kind));
        Assert.Equal(2, (await repo.ListProjectAuditAsync(id, 100, default)).Count(a => a.Action == "bom.header.history.sync"));
        Assert.Equal(draft.Id, Assert.Single(await repo.ListReleasePackagesAsync(id, default)).Id);
        Assert.Equal(U9BomContract.ModifyPath, Assert.Single(u9.Attempts));
        Assert.Equal(oldLine, u9.Reader.RootBom.Components[0]);
        Assert.Equal(rows.Select(row => (row.DrawingNumber, row.Quantity)).Order(),
            u9.Reader.RootBom.Components.Skip(1).Select(row => (row.ItemCode!, row.UsageQty!.Value)).Order());
        Assert.Equal(ProjectBomU9SyncState.UpToDate, (await sync.PreviewAsync(id, Kind, "admin", UserRole.Administrator, default)).State);
        output.WriteLine($"A1 保留历史子件，新增 47 行，单次写入并回查，BOM 查询 {u9.Reader.BomQueryCount} 次。");
    }

    private static async Task PrepareApprovalAsync(IPdmRepository repo, Guid id)
    {
        var unit = await repo.SaveOrganizationUnitAsync(new(null, Company, null, "BZH-DQ", "电气标准化",
            OrganizationUnitKind.Department, true, 0), default);
        foreach (var person in new[] { Author, Lead })
        {
            await repo.CreateUserAsync(new(Guid.NewGuid(), person, person == Lead ? "模拟主管" : "模拟工程师", "unused",
                person == Lead ? UserRole.Approver : UserRole.Engineer, true,
                RoleCode: person == Lead ? "Approver" : "HardwareEngineer", CompanyId: Company), default);
            await repo.SetOrganizationMembershipsAsync(person, [unit.Id], unit.Id, default);
        }
        await repo.SetOrganizationUnitManagersAsync(unit.Id, Lead, [Author], default);
        var auth = AuthorizationPolicy.UpdateRole(await repo.GetAuthorizationSettingsAsync(default), "HardwareEngineer",
            [.. ElectricalReleasePermissions.Codes, AuthorizationActions.BusinessNotifications]);
        auth = AuthorizationPolicy.UpdateRole(auth, "Approver", [ElectricalApprovalPermissions.Final, AuthorizationActions.BusinessNotifications]);
        await repo.SaveAuthorizationSettingsAsync(auth, auth.Revision, default);
        await repo.SetProjectPhaseOwnersAsync(id, new Dictionary<string, string> { ["ElectricalHardware"] = Author }, "admin", default);
        var settings = await repo.GetSystemSettingsAsync(default);
        var flow = settings.ApprovalWorkflows.Electrical with
        {
            Layout = null, Steps = [
                new(ApprovalStage.HardwareEngineer, "发布人员自审", ApprovalAssigneeSource.Submitter),
                new(ApprovalStage.StandardizationSupervisor, "标准化主管终审", ApprovalAssigneeSource.FixedUnitManager, null, unit.Id)]
        };
        await repo.UpdateSystemSettingsAsync(settings with { ApprovalWorkflows = settings.ApprovalWorkflows with { Electrical = flow } }, default);
    }

    // 写入尝试先计数，避免发布后被恢复逻辑捕获的异常掩盖误写。
    private sealed class SimulatedU9 : IU9OpenApiClient
    {
        public readonly List<string> Attempts = [];
        public bool AllowBomUpdates { get; set; }
        public int Reads { get; private set; }
        public readonly BomHeaderServiceTests.ApprovalAutomationClient Reader = new()
        {
            PreserveHistoricalRoot = true,
            RootBom = new("old-" + Electrical, Electrical, "电气件BOM", "A1", "7", null, 0, 1, "001", null,
                DateTimeOffset.UnixEpoch, null, 2, 0, 0, ProjectCode, "历史说明", null, false, 0, 0,
                [new(10, "legacy", "01010000123", "历史继电器", null, 2, "001", null, 1, 0, true, null, null, null, null, 0, 0, false, false)], "历史来源")
        };

        public async Task<string> ReadElectricalAsync()
        {
            var query = JsonSerializer.Serialize(new[] { new { ItemMaster = new { Code = Electrical } } });
            var result = await Reader.QueryBomsAsync("", "", "", query, default);
            var bom = Assert.Single(result.Boms);
            Assert.Equal("A1", bom.BomVersionCode);
            var component = Assert.Single(bom.Components);
            Assert.Equal("01010000123", component.ItemCode);
            Assert.Equal(2m, component.UsageQty);
            Assert.Equal(0, Reader.ItemWriteCount + Reader.BomWriteCount);
            return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(bom)));
        }

        public Task<HistoricalBomSnapshot> ReadHistoricalHeadersAsync(U9AuthenticationRequest auth, IReadOnlyList<string> projects, CancellationToken ct)
        {
            Reads++;
            U9ItemReference Old(string code, string name) => new("old-" + code, code, name, ProjectCode, code[..4], U9UnitCode: "001")
                { CreationAttributes = new Dictionary<string, string?> { ["Effective.IsEffective"] = "true" } };
            return Task.FromResult(new HistoricalBomSnapshot(
                [Old(Master, "设备"), Old(Electrical, "电气件BOM"), Old(Other, "非标机加件合集")],
                [new(Master, "1", Electrical, true), new(Master, "1", Other, true)]));
        }

        public Task<U9BusinessBatchResult> PostBatchAsync(string url, string path, string token, string json, CancellationToken ct)
        {
            Attempts.Add(path);
            if (AllowBomUpdates && path == U9BomContract.ModifyPath)
                return Reader.PostBatchAsync(url, path, token, json, ct);
            throw new InvalidOperationException("模拟验收禁止写入");
        }

        public Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken ct) =>
            Reader.AuthenticateAsync(request, ct);
        public Task<U9ItemQueryResult> QueryItemsAsync(string url, string path, string token, string json, CancellationToken ct) =>
            Reader.QueryItemsAsync(url, path, token, json, ct);
        public Task<U9UomQueryResult> QueryUomsAsync(string url, string token, string json, CancellationToken ct) =>
            Reader.QueryUomsAsync(url, token, json, ct);
        public Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(string url, string path, string token, string json, CancellationToken ct) =>
            Reader.QueryCustomerReferencesAsync(url, path, token, json, ct);
    }
}
