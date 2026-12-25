using System.Diagnostics;
using System.Reflection;
using Upton.Pdm.Application;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;
using static Upton.Pdm.Domain.Tests.ArchiveBatchTests;

namespace Upton.Pdm.Domain.Tests;

public sealed partial class BomAssemblyClassificationTests(ITestOutputHelper output)
{
    private const string Actor = "admin";
    private const UserRole Role = UserRole.Administrator;

    private sealed class Fixture
    {
        public InMemoryPdmRepository Repository { get; } = BusinessTestRepository.Create(TimeProvider.System);
        public PdmWorkflowService Workflow { get; private set; } = null!;
        public Guid ProjectId => project.Id;
        private Project project = null!;
        private readonly Guid session = Guid.NewGuid();

        public static async Task<Fixture> Create()
        {
            var f = new Fixture();
            f.project = await f.Repository.CreateProjectAsync(new("TREE-" + Guid.NewGuid().ToString("N"), "整件发布",
                Actor, "vault", "release"), Actor, default);
            f.Workflow = new PdmWorkflowService(f.Repository,
                DispatchProxy.Create<IFileStorage, ArchiveBatchReadReuseTests.Files>(), null!, TimeProvider.System);
            return f;
        }

        public async Task<DocumentReferenceNode> Add(string code, string? kind,
            DocumentReferenceNode[]? children = null, bool root = false, string unit = "个")
        {
            var doc = await Register(Repository, project, code,
                children is null ? DocumentKind.Part : DocumentKind.Assembly, session);
            var tree = Node(doc) with { Children = children ?? [] };
            var properties = new Dictionary<string, string?>
            {
                ["全局/物料分类"] = kind, ["全局/物料编码"] = code, ["全局/物料名称"] = code,
                ["全局/单位"] = unit, ["全局/型号"] = "MODEL", ["全局/品牌"] = "TEST"
            };
            var result = await Repository.CheckInVersionAsync(doc.Id, Actor, session,
                Commit(project, doc, tree, 'A', root) with { Properties = properties }, default);
            return tree with { Revision = result.Version!.Revision };
        }

        public Task<BomGenerationResult> Generate() => Workflow.GenerateMechanicalBomAsync(ProjectId, true, Actor, Role, default);
        public Task<IReadOnlyList<BomItem>> Edit(Guid id, BomKind kind) =>
            Workflow.BatchUpdateBomItemsAsync(ProjectId, new([id], ["kind"], kind), Actor, Role, default);
        public async Task<BomItem[]> Active(BomKind kind) =>
            (await Repository.GetBomAsync(ProjectId, kind, default)).Where(row => !row.IsPendingRemoval && !row.IsManuallyExcluded).ToArray();
    }

    [Theory]
    [InlineData("标准件", BomKind.Standard)]
    [InlineData("非标件", BomKind.NonStandard)]
    [InlineData("虚拟件", BomKind.Virtual)]
    [InlineData("部件图", BomKind.ComponentDrawing)]
    [InlineData("外购件", BomKind.Unclassified)]
    [InlineData("自制件", BomKind.Unclassified)]
    [InlineData("Standard", BomKind.Unclassified)]
    [InlineData(null, BomKind.Unclassified)]
    public async Task RootAndNestedAssembliesUseSameFourClasses(string? kind, BomKind expected)
    {
        var f = await Fixture.Create();
        var child = await f.Add("B", "标准件");
        var assembly = await f.Add("A", kind, [child with { InstancePath = "A/B-1", Quantity = 4 }], true);
        var result = await f.Generate();
        Assert.Equal(expected, Assert.Single(await f.Active(expected), item => item.SourceDocumentId == assembly.DocumentId).Kind);
        Assert.Equal(expected == BomKind.ComponentDrawing ? 4 : 0,
            result.StandardItems.Where(item => item.SourceDocumentId == child.DocumentId).Sum(item => item.Quantity));
        Assert.Single((await f.Repository.GetLatestReferenceSnapshotAsync(f.ProjectId, default))!.Root.Children);
        if (expected != BomKind.ComponentDrawing)
        {
            var report = await f.Workflow.CheckMechanicalClassificationAsync(f.ProjectId, null, Actor, Role, default);
            Assert.Contains(report.Items, item => item.InstancePath == "A/B-1" && item.EffectiveQuantity is 0 or null);
        }
    }

    [Theory]
    [InlineData("标准件", 3)]
    [InlineData("非标件", 3)]
    [InlineData("虚拟件", 3)]
    [InlineData("其他", 3)]
    [InlineData("部件图", 11)]
    public async Task SameCodeCountsOnlyEffectiveInstances(string kind, int expected)
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        var plate = await f.Add("C", "非标件");
        var assembly = await f.Add("A", kind, [screw with { InstancePath = "TOP/A/B", Quantity = 4 },
            plate with { InstancePath = "TOP/A/C" }]);
        await f.Add("TOP", "部件图", [
            assembly with { InstancePath = "TOP/A", Quantity = 2 },
            screw with { InstancePath = "TOP/B-1", Status = ReferenceNodeStatus.Hidden },
            screw with { InstancePath = "TOP/B-2", Quantity = 2, Status = ReferenceNodeStatus.Lightweight },
            screw with { InstancePath = "TOP/B-3", Status = ReferenceNodeStatus.Suppressed },
            screw with { InstancePath = "TOP/B-4", IsExcludedFromBom = true },
            screw with { InstancePath = "TOP/B-5", IsSuppressed = true, Status = ReferenceNodeStatus.Hidden },
            assembly with { InstancePath = "TOP/A-2", IsExcludedFromBom = true },
            assembly with { InstancePath = "TOP/A-3", IsSuppressed = true },
            assembly with { InstancePath = "TOP/A-4", DocumentId = null, Status = ReferenceNodeStatus.Virtual }
        ], true);
        var rows = await f.Generate();
        Assert.Equal(expected, rows.StandardItems.Where(item => item.DrawingNumber == "B").Sum(item => item.Quantity));
        Assert.Equal(kind == "部件图" ? 2 : 0, rows.NonStandardItems.Where(item => item.DrawingNumber == "C").Sum(item => item.Quantity));
        if (kind == "非标件") Assert.Equal(2, Assert.Single(rows.NonStandardItems).Quantity);
        var mechanical = rows.StandardItems.Concat(rows.NonStandardItems).ToArray();
        var readiness = await f.Workflow.ReadFormalReleaseIssuesAsync(f.ProjectId, BomKind.Standard, null, Actor, default);
        foreach (var item in mechanical.Where(row => row.Kind == BomKind.Standard))
            Assert.DoesNotContain(readiness[item.Id], message => message.Contains("整件") || message.Contains("上级"));
    }

    [Fact]
    public async Task ChangeOfAssemblyClassificationReconcilesChildrenAndPreservesManualTotals()
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        var assembly = await f.Add("A", "部件图", [screw with { InstancePath = "TOP/A/B", Quantity = 4 }]);
        await f.Add("TOP", "部件图", [assembly with { InstancePath = "TOP/A", Quantity = 2 },
            screw with { InstancePath = "TOP/B", Quantity = 3 }], true);
        var initial = await f.Generate();
        var id = Assert.Single(initial.ComponentDrawingItems, item => item.DrawingNumber == "A").Id;
        Assert.Equal(11, initial.StandardItems.Sum(item => item.Quantity));
        await f.Edit(id, BomKind.NonStandard);
        var outside = Assert.Single(await f.Active(BomKind.Standard));
        Assert.Equal(3, outside.Quantity);
        Assert.Equal(2, Assert.Single(await f.Active(BomKind.NonStandard)).Quantity);
        Assert.DoesNotContain(await f.Workflow.GetBomSourceDataAsync(f.ProjectId, Actor, Role, default),
            row => row.SourceInstancePath == "TOP/A/B");
        await f.Edit(id, BomKind.ComponentDrawing);
        Assert.Equal(11, (await f.Active(BomKind.Standard)).Sum(row => row.Quantity));
        var summary = outside with { Quantity = 12, IsSummaryQuantity = true, IsManuallyOverridden = true };
        await f.Repository.ReplaceBomAsync(f.ProjectId, BomKind.Standard, [summary], default);
        await f.Edit(id, BomKind.Virtual);
        var saved = Assert.Single(await f.Active(BomKind.Standard));
        Assert.Equal(12, saved.Quantity);
        Assert.Equal("AssemblyQuantityMismatch", saved.ReconciliationStatus);
        Assert.Contains("有效数量 3", saved.ReconciliationNote);
        Assert.Empty(await f.Active(BomKind.NonStandard));
        Assert.Equal(12, Assert.Single((await f.Generate()).StandardItems).Quantity);
        await f.Repository.ReplaceBomAsync(f.ProjectId, BomKind.Standard, [saved with { Quantity = 11 }], default);
        await f.Edit(id, BomKind.ComponentDrawing);
        var restored = Assert.Single(await f.Active(BomKind.Standard));
        Assert.Equal(11, restored.Quantity);
        Assert.NotEqual("AssemblyQuantityMismatch", restored.ReconciliationStatus);
    }

    [Fact]
    public async Task UnknownRootCanBeClassifiedAndElectricalIsIndependent()
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        await f.Add("TOP", null, [screw with { InstancePath = "TOP/B", Quantity = 4 }], true);
        var pending = Assert.Single((await f.Generate()).UnclassifiedItems);
        await Assert.ThrowsAsync<PdmRuleException>(() => f.Edit(pending.Id, BomKind.Electrical));
        await f.Workflow.ResolveBomItemAsync(f.ProjectId, pending.Id, new("classify", BomKind.ComponentDrawing), Actor, Role, default);
        Assert.Equal(4, Assert.Single(await f.Active(BomKind.Standard)).Quantity);
        Assert.Empty(await f.Active(BomKind.Electrical));
    }

    [Fact]
    public async Task RepeatedInstanceAndNonPurchasingUnitAreIgnored()
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        var other = await f.Add("C", "虚拟件", unit: "不可用单位");
        await f.Add("TOP", "部件图", [screw with { InstancePath = "TOP/B" },
            screw with { InstancePath = "TOP/B" }, other], true, unit: "无此单位");
        Assert.Equal(1, Assert.Single((await f.Generate()).StandardItems).Quantity);
        var report = await f.Workflow.CheckMechanicalClassificationAsync(f.ProjectId, null, Actor, Role, default);
        Assert.Contains(report.Items, row => row.Status == "重复实例");
    }

    [Fact]
    public async Task LegacyInternalRowCannotBePublishedBeforeReconciliation()
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", "标准件");
        await f.Add("TOP", "非标件", [screw with { InstancePath = "TOP/B", Quantity = 4 }], true);
        var legacy = new BomItem(Guid.NewGuid(), f.ProjectId, BomKind.Standard, 1, "B", "B", 4, "个", null, null, "W1", true)
        {
            Source = "Auto", SourceDocumentId = screw.DocumentId, SourceInstancePath = "TOP/B", SourceConfiguration = screw.Configuration
        };
        await f.Repository.ReplaceBomAsync(f.ProjectId, BomKind.Standard, [legacy], default);
        var issues = await f.Workflow.ReadFormalReleaseIssuesAsync(f.ProjectId, BomKind.Standard, null, Actor, default);
        Assert.Contains(issues[legacy.Id], issue => issue.Contains("整件"));
        await f.Generate();
        Assert.Empty(await f.Active(BomKind.Standard));
        Assert.Equal("InsideWholeAssembly", Assert.Single(await f.Repository.GetBomAsync(f.ProjectId, BomKind.Standard, default)).ReconciliationStatus);
        await Assert.ThrowsAsync<PdmRuleException>(() =>
            f.Workflow.ResolveBomItemAsync(f.ProjectId, legacy.Id, new("retain", null), Actor, Role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => f.Edit(legacy.Id, BomKind.NonStandard));
    }

    [Theory]
    [InlineData("pending")]
    [InlineData("suppressed")]
    [InlineData("excluded")]
    [InlineData("unknownParent")]
    [InlineData("unknownPart")]
    public async Task LegacyRowChecksItsOwnClassAndEveryAncestor(string condition)
    {
        var f = await Fixture.Create();
        var screw = await f.Add("B", condition == "unknownPart" ? null : "标准件");
        var nested = await f.Add("A", condition == "unknownParent" ? null : "部件图",
            [screw with { InstancePath = "TOP/A/B" }]);
        await f.Add("TOP", "部件图", [nested with
        {
            InstancePath = "TOP/A", IsSuppressed = condition == "suppressed",
            IsExcludedFromBom = condition == "excluded", BomExclusionPending = condition == "pending"
        }, screw with { InstancePath = "TOP/B" }], true);
        var legacy = new BomItem(Guid.NewGuid(), f.ProjectId, BomKind.Standard, 1, "B", "B", 1, "个", null, null, "W1", true)
        {
            Source = "Auto", SourceDocumentId = screw.DocumentId, SourceInstancePath = "TOP/A/B", SourceConfiguration = screw.Configuration
        };
        var outside = legacy with { Id = Guid.NewGuid(), SourceInstancePath = "TOP/B", Sequence = 2 };
        await f.Repository.ReplaceBomAsync(f.ProjectId, BomKind.Standard, [legacy, outside], default);
        var issues = await f.Workflow.ReadFormalReleaseIssuesAsync(f.ProjectId, BomKind.Standard, null, Actor, default);
        Assert.Contains(issues[legacy.Id], issue => issue.Contains("待分类") || issue.Contains("尚未核实"));
        if (condition != "unknownPart")
            Assert.DoesNotContain(issues[outside.Id], issue => issue.Contains("待分类") || issue.Contains("尚未核实"));
    }

    [Fact]
    public async Task UnusedInternalUnitsDoNotBlockIndependentOrder()
    {
        var f = await Fixture.Create();
        var invalid = await f.Add("C", "非标件", unit: "不识别的单位");
        var assembly = await f.Add("A", "非标件", [invalid with { InstancePath = "TOP/A/C" }]);
        var screw = await f.Add("B", "标准件");
        await f.Add("TOP", "部件图", [assembly with { InstancePath = "TOP/A", Quantity = 2 },
            .. Enumerable.Range(0, 1000).Select(i => screw with { InstancePath = $"TOP/B-{i}" })], true);
        for (var run = 0; run < 2; run++)
        {
            var start = Stopwatch.GetTimestamp();
            var result = await f.Generate();
            output.WriteLine($"1000 个外部实例 + 1 个整件，第 {run + 1} 次生成 {Stopwatch.GetElapsedTime(start).TotalMilliseconds:F2} ms");
            Assert.Equal(1000, result.StandardItems.Sum(item => item.Quantity));
            Assert.Equal(2, Assert.Single(result.NonStandardItems).Quantity);
        }
    }
}
