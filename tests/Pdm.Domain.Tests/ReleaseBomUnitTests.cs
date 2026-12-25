using System.Diagnostics;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using static Upton.Pdm.Domain.Tests.ArchiveBatchTests;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class Phase1ReleaseWorkflowTests
{
    private static async Task<PdmDocument> ArchiveUnitSourceAsync(IPdmRepository repository, Project project,
        string invalidUnit = "异常原文", int copies = 1)
    {
        var session = Guid.NewGuid();
        var part = await Register(repository, project, "UNIT-PART", DocumentKind.Part, session);
        var assembly = await Register(repository, project, "UNIT-ROOT", DocumentKind.Assembly, session);
        var partCommit = Commit(project, part, Node(part), 'A') with
        {
            Properties = new Dictionary<string, string?>
            {
                ["物料分类"] = "标准件", ["图号"] = part.DrawingNumber, ["名称"] = part.Name,
                ["配置:待核实/物料编码"] = "DUP-UNIT", ["配置:正常/物料编码"] = "NORMAL-UNIT",
                ["配置:待核实/单位"] = invalidUnit, ["配置:正常/单位"] = "件", ["全局/单位"] = "个"
            }
        };
        var tree = Node(assembly) with
        {
            Children = [Node(part) with { Configuration = "待核实", InstancePath = "part/bad" },
                .. Enumerable.Range(1, copies).Select(i => Node(part) with { Configuration = "正常", InstancePath = $"part/{i}" })]
        };
        await repository.CheckInBatchVersionsAsync(Guid.NewGuid(), "unit-source", "admin", session,
            [new(part.Id, partCommit), new(assembly.Id, ComponentRoot(project, assembly, tree, 'B'))], default);
        return part;
    }

    private static BomItem UnitReleaseItem(int sequence, Guid? source = null, bool invalid = false) =>
        new(Guid.NewGuid(), ProjectId, BomKind.Standard, sequence, $"UNIT-{sequence}", "已维护物料", 4, "个", null, "M1", "W1", true)
        {
            SourceDocumentId = source,
            SourceConfiguration = source is null ? null : invalid ? "待核实" : "正常",
            SourceInstancePath = source is null ? null : invalid ? "part/bad" : "part/1",
            IsManuallyOverridden = invalid
        };

    private static Task<ReleasePackage> CreateUnitDraftAsync(PdmWorkflowService workflow, Guid selectedId) =>
        workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "提前发布", "未指定", null,
            ReleaseScope.StandardLongLead, [selectedId], "admin", UserRole.Administrator, default);

    [Fact]
    public async Task ReleaseBomUnit_PreviewAndSelectedInvalidSourceWarnWithoutOverwritingTrustedItems()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var publisher = new RecordingPublisher();
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), publisher, TimeProvider.System);
        var part = await ArchiveUnitSourceAsync(repository, (await repository.FindProjectAsync(ProjectId, default))!);
        var bad = UnitReleaseItem(1, part.Id, true);
        var good = UnitReleaseItem(2, part.Id);
        var missing = UnitReleaseItem(3) with { DrawingNumber = "" };
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [bad, good, missing], default);
        var trusted = (await repository.ReadArchiveBomSourceAsync(ProjectId, default)).Items;

        var readiness = await workflow.ReadFormalReleaseIssuesAsync(ProjectId, BomKind.Standard, null, "admin", default);
        Assert.Contains(readiness[bad.Id], issue => issue.Contains("计量单位待核实"));
        Assert.Empty(readiness[good.Id]);
        Assert.Contains("缺少物料编码", readiness[missing.Id]);
        Assert.Equal(0, publisher.PrepareCalls);

        var preview = await Assert.ThrowsAsync<ArchiveBomUnitException>(() =>
            workflow.GenerateMechanicalBomAsync(ProjectId, false, "admin", UserRole.Administrator, default));
        Assert.Contains("计量单位", preview.Message);
        Assert.DoesNotContain("异常原文", preview.Message);
        Assert.Equal("待核实", preview.Wait.Configuration);
        var create = await Assert.ThrowsAsync<PdmRuleException>(() => CreateUnitDraftAsync(workflow, bad.Id));
        Assert.Contains("计量单位待核实", create.Message);
        Assert.Contains(bad.DrawingNumber, create.Message);
        Assert.DoesNotContain("异常原文", create.Message);
        Assert.Equal(0, publisher.PrepareCalls);

        var draft = await CreateUnitDraftAsync(workflow, good.Id);
        var longLeadReadiness = await workflow.ReadFormalReleaseIssuesAsync(ProjectId, BomKind.Standard, draft.Id, "admin", default, longLead: true);
        Assert.Equal(readiness.SelectMany(row => row.Value), longLeadReadiness.SelectMany(row => row.Value));
        var update = await Assert.ThrowsAsync<PdmRuleException>(() => workflow.UpdateReleasePackageDraftAsync(
            draft.Id, "修改", [bad.Id], new Dictionary<Guid, decimal> { [bad.Id] = 1 }, "admin", UserRole.Administrator, default));
        Assert.Contains("计量单位待核实", update.Message);
        var retained = (await repository.FindReleasePackageAsync(draft.Id, default))!;
        Assert.Equal(good.Id, Assert.Single(retained.StandardBomSnapshot).Id);
        Assert.Equal(1, publisher.PrepareCalls);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
        Assert.Equal(trusted, (await repository.ReadArchiveBomSourceAsync(ProjectId, default)).Items);
    }

    [Fact]
    public async Task ReleaseBomUnit_ChecksOldDraftOnSubmissionButLeavesManualItemIndependent()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var part = await ArchiveUnitSourceAsync(repository, (await repository.FindProjectAsync(ProjectId, default))!);
        var bad = UnitReleaseItem(1, part.Id, true);
        var manual = UnitReleaseItem(2);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [bad, manual], default);
        var draft = await CreateUnitDraftAsync(workflow, manual.Id);
        var existing = draft with { Id = Guid.NewGuid(), Number = "RP-OLD-UNIT",
            SelectedBomItemIds = [bad.Id], StandardBomSnapshot = [bad] };
        await repository.CreateReleasePackageAsync(existing, default);
        var error = await Assert.ThrowsAsync<PdmRuleException>(() =>
            workflow.SubmitReleasePackageAsync(existing.Id, "admin", UserRole.Administrator, default));
        Assert.Contains("计量单位待核实", error.Message);
        Assert.Equal(ReleasePackageState.Draft, (await repository.FindReleasePackageAsync(existing.Id, default))!.State);
        var submitted = await workflow.SubmitReleasePackageAsync(draft.Id, "admin", UserRole.Administrator, default);
        Assert.NotEqual(ReleasePackageState.Draft, submitted.State);
    }

    [Fact]
    public async Task ReleaseBomUnit_DifferentProjectWithSameNamesDoesNotAffectValidUnit()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var other = await repository.CreateProjectAsync(
            new("OTHER-UNIT", "同名来源", "admin", "vault", "release"), "admin", default);
        await ArchiveUnitSourceAsync(repository, other);
        var part = await ArchiveUnitSourceAsync(repository, (await repository.FindProjectAsync(ProjectId, default))!, "件");
        var item = UnitReleaseItem(1, part.Id, true);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item], default);
        var draft = await CreateUnitDraftAsync(workflow, item.Id);
        Assert.Equal(item.Id, Assert.Single(draft.StandardBomSnapshot).Id);
    }

    [Fact]
    public async Task ReleaseBomUnit_LegacyReviewChecksOnlyIncludedSourcesAndKeepsFrozenPackage()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        var workflow = new PdmWorkflowService(repository, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        await PrepareApprovedNonStandardDrawingReviewAsync(repository, workflow);
        var root = (await repository.GetLatestReferenceSnapshotAsync(ProjectId, default))!;
        var part = await repository.RegisterDocumentAsync(
            new(ProjectId, "BAD-UNIT", "无关物料", "BAD-UNIT.SLDPRT", DocumentKind.Part), "admin", default);
        var version = await CheckInAsync(repository, part.Id, "admin", new Dictionary<string, string?> { ["单位"] = "10" }, 'C');
        Assert.NotNull(version.Version);
        await CheckInAsync(repository, root.RootDocumentId, "admin", new Dictionary<string, string?> { ["物料分类"] = "部件图" }, 'D', isProjectRoot: true,
            children: [.. root.Root.Children, Node(part) with { Revision = version.Version.Revision }]);
        var draft = await workflow.CreateReleasePackageAsync(ProjectId, null, "RP-UNIT-FROZEN",
            "admin", "admin", "admin", UserRole.Administrator, default);
        var published = await PublishAsync(workflow, draft);
        Assert.Equal(ReleasePackageState.Published, published.State);
        Assert.DoesNotContain(published.NonStandardBomSnapshot, row => row.SourceDocumentId == part.Id);
        Assert.NotEmpty(published.NonStandardBomSnapshot);
        var preview = await Assert.ThrowsAsync<ArchiveBomUnitException>(() =>
            workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default));
        Assert.Equal(part.Id, preview.Wait.SourceDocumentId);
        Assert.Equal(ReleasePackageState.Published, (await repository.FindReleasePackageAsync(draft.Id, default))!.State);
    }

    public class ReleaseUnitReadCounter : DispatchProxy
    {
        public IPdmRepository Target = null!;
        public List<Guid[]> Calls { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IPdmRepository.ListBomSourceVersionPropertiesAsync))
                Calls.Add(((IEnumerable<Guid>)args![0]!).ToArray());
            return method.Invoke(Target, args);
        }
    }

    [Fact]
    public async Task ReleaseBomUnit_ManualSaveKeepsSourceDuplicateDetectionWhenUnitIsUnknown()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ArchiveUnitSourceAsync(repository, (await repository.FindProjectAsync(ProjectId, default))!);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [], default);
        var proxy = DispatchProxy.Create<IPdmRepository, ReleaseUnitReadCounter>();
        var counter = (ReleaseUnitReadCounter)proxy;
        counter.Target = repository;
        var workflow = new PdmWorkflowService(proxy, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var saved = await workflow.ReplaceBomAsync(ProjectId, BomKind.Standard,
            [new BomItemInput(1, "DUP-UNIT", "同号手工件", 1, "件", null, "M1", "W1", true),
             new BomItemInput(2, "UNIQUE-UNIT", "独立手工件", 2, "台", null, "M2", "W1", true)],
            "admin", UserRole.Administrator, default);
        Assert.Single(counter.Calls);
        Assert.Equal("DuplicateSourcePending", Assert.Single(saved, row => row.DrawingNumber == "DUP-UNIT").ReconciliationStatus);
        var unrelated = Assert.Single(saved, row => row.DrawingNumber == "UNIQUE-UNIT");
        Assert.NotEqual("DuplicateSourcePending", unrelated.ReconciliationStatus);
        Assert.Equal(2, unrelated.Quantity);
        Assert.Equal("002", unrelated.Unit);
        Assert.All(saved, row => Assert.Null(row.SourceDocumentId));
        var preview = await Assert.ThrowsAsync<ArchiveBomUnitException>(() =>
            workflow.GetBomSourceDataAsync(ProjectId, "admin", UserRole.Administrator, default));
        Assert.Equal("待核实", preview.Wait.Configuration);
    }

    [Fact]
    public async Task ReleaseBomUnit_BatchesRepeatedInstancesAndSkipsElectricalRelease()
    {
        var repository = global::Upton.Pdm.Domain.Tests.BusinessTestRepository.Create(TimeProvider.System);
        await ConfigureApprovalWorkflowsAsync(repository);
        var project = (await repository.FindProjectAsync(ProjectId, default))!;
        var part = await ArchiveUnitSourceAsync(repository, project, copies: 1000);
        var item = UnitReleaseItem(1, part.Id) with { SourceInstancePath = null, IsSummaryQuantity = true };
        var manual = UnitReleaseItem(2);
        await repository.ReplaceBomAsync(ProjectId, BomKind.Standard, [item, manual], default);
        var proxy = DispatchProxy.Create<IPdmRepository, ReleaseUnitReadCounter>();
        var counter = (ReleaseUnitReadCounter)proxy;
        counter.Target = repository;
        var workflow = new PdmWorkflowService(proxy, new UnusedFileStorage(), new RecordingPublisher(), TimeProvider.System);
        var electrical = await workflow.CreateScopedReleasePackageAsync(ProjectId, null, "", "", "", "未指定", null,
            ReleaseScope.ElectricalFormal, CurrentIds(repository, BomKind.Electrical), "admin", UserRole.Administrator, default);
        Assert.Equal(ReleasePackageState.Draft, electrical.State);
        Assert.Empty(counter.Calls);
        foreach (var selected in new[] { manual, item, manual, item })
        {
            counter.Calls.Clear();
            var start = Stopwatch.GetTimestamp();
            var draft = await CreateUnitDraftAsync(workflow, selected.Id);
            var elapsed = Stopwatch.GetElapsedTime(start);
            if (selected == manual) Assert.Empty(counter.Calls);
            else
            {
                var root = Assert.Single(await repository.ListDocumentsAsync(ProjectId, default), d => d.DrawingNumber == "UNIT-ROOT");
                Assert.Equal(new[] { root.Id, part.Id }.Order(), Assert.Single(counter.Calls).Order());
            }
            simulationOutput.WriteLine($"1000 个重复实例，选中 {selected.DrawingNumber}，批读 {counter.Calls.Count} 次，创建草稿 {elapsed.TotalMilliseconds:F2} 毫秒");
            await workflow.DeleteReleasePackageDraftAsync(draft.Id, "admin", UserRole.Administrator, default);
        }
    }
}
