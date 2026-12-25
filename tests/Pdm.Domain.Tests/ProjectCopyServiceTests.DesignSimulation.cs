using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Pdm.Domain.Tests;

public sealed partial class ProjectCopyServiceTests
{
    private sealed record CopyScenario(InMemoryPdmRepository Store, Project Source, Project Target,
        ProjectCopyService Copy, BomFinalizationService Finals)
    {
        internal const string Actor = "admin";
        internal const UserRole Role = UserRole.Administrator;
        internal static readonly ProjectCopyOptions OnlyBom = new(false, false, true, false, []);
        private static readonly DateTimeOffset Epoch = new(2026, 12, 15, 8, 0, 0, TimeSpan.Zero);
        internal static async Task<CopyScenario> Create()
        {
            var clock = TimeProvider.System;
            var repo = new InMemoryPdmRepository(clock);
            await ConfigureCopyActorAsync(repo);
            var root = Path.Combine(Path.GetTempPath(), "copy-sim-" + Guid.NewGuid().ToString("N"));
            Task<Project> New(string code) => repo.CreateProjectAsync(new(code, "模拟项目" + code, Actor,
                Path.Combine(root, code, "vault"), Path.Combine(root, code, "release")), Actor, default);
            var service = new ProjectCopyService(repo, null!, new InMemoryProjectFileRepository(clock), null!,
                new InMemoryValidationPlanRepository(), clock);
            return new(repo, await New("SOURCE"), await New("TARGET"), service, new(repo, clock));
        }

        internal BomItem Item(BomKind kind, decimal quantity, string code = "MX-001", int sequence = 1) =>
            new(Guid.NewGuid(), Source.Id, kind, sequence, code, $"模拟物料{sequence}", quantity, "001", null, null, "", true);

        internal ReleasePackage Package(int day, ReleaseScope scope, params BomItem[] items)
        {
            var at = Epoch.AddDays(day);
            return new(Guid.NewGuid(), Source.Id, $"SIM-{day:00}-{scope}", ReleasePackageState.Published, null, "", "", [], at, at, null)
            {
                Scope = scope, CreatesManufacturingBaseline = false, WholeSetMultiplier = 3,
                StandardBomSnapshot = items.Where(item => item.Kind == BomKind.Standard).ToArray(),
                NonStandardBomSnapshot = items.Where(item => item.Kind == BomKind.NonStandard).ToArray(),
                ElectricalBomSnapshot = items.Where(item => item.Kind == BomKind.Electrical).ToArray(),
                SelectedBomItemIds = items.Select(item => item.Id).ToArray()
            };
        }

        internal async Task Seed(params ReleasePackage[] packages)
        {
            foreach (var p in packages) await Store.CreateReleasePackageAsync(p, default);
        }

        internal Task<BomFinalization> Pin(ReleasePackage p, BomKind kind, Guid? previous = null) =>
            Finals.SetAsync(Source.Id, kind, p.Id, previous, Actor, Role, default);
        internal Task<ProjectCopyPreview> Preview() => Copy.PreviewAsync(Source.Id, Target.Id, OnlyBom, Actor, Role, default);
        internal Task<ProjectCopyResult> Execute(ProjectCopyPreview preview) =>
            Copy.ExecuteAsync(Source.Id, Target.Id, OnlyBom with { DesignReviewToken = preview.DesignReviewToken }, Actor, Role, default);
        internal Task<IReadOnlyList<BomItem>> Copied(BomKind kind) => Store.GetBomAsync(Target.Id, kind, default);
    }

    [Fact]
    public async Task ThreeKindsUseIndependentPinsAndRejectStalePreviewWithoutCopyingAnyRows()
    {
        var s = await CopyScenario.Create();
        var st = s.Item(BomKind.Standard, 2);
        var ns = s.Item(BomKind.NonStandard, 3);
        var el = s.Item(BomKind.Electrical, 4);
        var standard = s.Package(1, ReleaseScope.StandardFormal, st);
        var special = s.Package(2, ReleaseScope.NonStandardWithDrawing, ns, st with { Quantity = 302 });
        var electric = s.Package(3, ReleaseScope.ElectricalFormal, el, ns with { Quantity = 303 });
        await s.Seed(special, electric, standard);
        var pin = await s.Pin(standard, st.Kind);
        await s.Pin(special, ns.Kind);
        var before = await s.Preview();
        Assert.True(before.RequiresDesignConfirmation);
        var nextStandard = s.Package(4, ReleaseScope.StandardSupplement, st with { Quantity = 12 });
        var nextSpecial = s.Package(5, ReleaseScope.NonStandardSupplement, ns with { Quantity = 13 });
        var nextElectric = s.Package(6, ReleaseScope.ElectricalSupplement, el with { Quantity = 14 });
        await s.Seed(nextElectric, nextSpecial, nextStandard);
        await Assert.ThrowsAsync<PdmConflictException>(() => s.Execute(before));
        var fresh = await s.Preview();
        Assert.Contains(fresh.DesignSources, x => x.Contains(nextElectric.Number));
        Assert.Contains(fresh.DesignSources, x => x.Contains(standard.Number));
        Assert.Contains(fresh.DesignSources, x => x.Contains(special.Number));
        var nextPin = await s.Pin(nextStandard, st.Kind, pin.Id);
        await s.Pin(standard, st.Kind, nextPin.Id);
        await Assert.ThrowsAsync<PdmConflictException>(() => s.Execute(fresh));
        await s.Pin(nextElectric, el.Kind);
        var final = await s.Preview();
        Assert.False(final.RequiresDesignConfirmation);
        Assert.Equal(3, final.BomItemCount);
        var purchase = s.Package(8, ReleaseScope.PlannedOutsidePurchase, st with { Quantity = 99 }, ns with { Quantity = 98 }, el with { Quantity = 97 });
        await s.Seed(s.Package(7, ReleaseScope.StandardLongLead, st with { Quantity = 45 }),
            s.Package(9, ReleaseScope.NonStandardLongLead, ns with { Quantity = 46 }),
            s.Package(10, ReleaseScope.ElectricalLongLead, el with { Quantity = 47 }),
            s.Package(11, ReleaseScope.ElectricalDrawing, el with { Quantity = 48 }),
            s.Package(12, ReleaseScope.Nameplate, ns with { Quantity = 49 }), purchase);
        foreach (var row in new[] { st, ns, el })
        {
            await s.Store.ReplaceBomAsync(s.Source.Id, row.Kind, [row with { Quantity = 77 }], default);
            Assert.Empty(await s.Copied(row.Kind));
        }
        Assert.Equal(final.DesignReviewToken, (await s.Preview()).DesignReviewToken);
        Assert.Equal(3, (await s.Execute(final)).BomItemCount);
        foreach (var row in new[] { st, ns, el with { Quantity = 14 } })
        {
            var copied = Assert.Single(await s.Copied(row.Kind));
            Assert.Equal(row.Quantity, copied.Quantity);
            Assert.Equal(row.DrawingNumber, copied.DrawingNumber);
            Assert.NotEqual(row.Id, copied.Id);
            Assert.Equal(s.Target.Id, copied.ProjectId);
            Assert.Equal(copied.Id, copied.ReleaseTrackingId);
            Assert.Null(copied.OutsidePurchaseOrigin);
        }
        Assert.False((await s.Preview()).CanExecute);
        await Assert.ThrowsAsync<PdmConflictException>(() => s.Execute(final));
        Assert.Empty(await s.Store.ListReleasePackagesAsync(s.Target.Id, default));
        Assert.Equal(12, (await s.Store.ListReleasePackagesAsync(s.Source.Id, default)).Count);
    }

    [Theory]
    [InlineData(BomKind.Standard, ReleaseScope.StandardFormal, ReleaseScope.StandardSupplement)]
    [InlineData(BomKind.NonStandard, ReleaseScope.NonStandardWithDrawing, ReleaseScope.NonStandardSupplement)]
    [InlineData(BomKind.Electrical, ReleaseScope.ElectricalFormal, ReleaseScope.ElectricalSupplement)]
    public async Task LatestNormalSupplementRemovesOldRepairsAndSeparateSpareOrders(BomKind kind, ReleaseScope formalScope, ReleaseScope changeScope)
    {
        var s = await CopyScenario.Create();
        var baseRow = s.Item(kind, 2);
        var extra = s.Item(kind, 8, "SPARE", 2);
        var newRow = s.Item(kind, 4, "DESIGN", 3);
        var first = s.Package(1, formalScope, baseRow);
        var increased = baseRow with { Quantity = 7 };
        var repair = s.Package(2, changeScope, increased, extra) with
        {
            ChangeReasonSelections = [new("Other", "repair", "计划外", "维修更换")]
        };
        var normal = s.Package(3, changeScope, increased, extra, newRow) with
        {
            SelectedBomItemIds = [newRow.Id], ChangeReasonSelections = [new("DesignIssue", "change", "设计原因", "设计修改")]
        };
        var later = s.Package(4, changeScope, increased with { Quantity = 60 }) with { ChangeReason = "其他 / 丢失补订" };
        var order = s.Package(5, ReleaseScope.PlannedOutsidePurchase, baseRow with { Quantity = 120 }, extra);
        await s.Seed(order, later, normal, repair, first);
        foreach (var bad in new[] { later, repair, order }) await Assert.ThrowsAsync<PdmRuleException>(() => s.Pin(bad, kind));
        var preview = await s.Preview();
        Assert.True(preview.RequiresDesignConfirmation);
        Assert.Contains(normal.Number, Assert.Single(preview.DesignSources));
        Assert.Equal(2, preview.BomItemCount);
        Assert.Equal(2, preview.PlannedOutsideRows.Count);
        var mixed = Assert.Single(preview.PlannedOutsideRows, r => r.SourceBomItemId == baseRow.Id);
        Assert.Equal(2, mixed.DesignQuantity);
        Assert.Equal(15, Assert.Single(mixed.Releases).PublishedQuantity);
        Assert.Equal(0, Assert.Single(preview.PlannedOutsideRows, r => r.SourceBomItemId == extra.Id).DesignQuantity);
        Assert.Equal(2, (await s.Execute(preview)).BomItemCount);
        var result = await s.Copied(kind);
        Assert.Equal(2, Assert.Single(result, item => item.DrawingNumber == baseRow.DrawingNumber).Quantity);
        Assert.Equal(4, Assert.Single(result, item => item.DrawingNumber == newRow.DrawingNumber).Quantity);
        Assert.DoesNotContain(result, item => item.DrawingNumber == extra.DrawingNumber);
    }

    [Fact]
    public async Task LegacyCombinedIncludesOldMechanicalAndAllThreeClassifications()
    {
        var s = await CopyScenario.Create();
        var std = s.Item(BomKind.Standard, 4);
        var old = s.Item(BomKind.Mechanical, 5);
        var electric = s.Item(BomKind.Electrical, 6);
        var package = s.Package(1, ReleaseScope.LegacyCombined, electric) with { MechanicalBomSnapshot = [std, old] };
        await s.Seed(package);
        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical }) await s.Pin(package, kind);
        var preview = await s.Preview();
        Assert.False(preview.RequiresDesignConfirmation);
        Assert.Equal(3, (await s.Execute(preview)).BomItemCount);
        Assert.Equal(4, Assert.Single(await s.Copied(BomKind.Standard)).Quantity);
        Assert.Equal(5, Assert.Single(await s.Copied(BomKind.NonStandard)).Quantity);
        Assert.Equal(6, Assert.Single(await s.Copied(BomKind.Electrical)).Quantity);
    }

    [Theory]
    [InlineData(ReleasePackageState.Draft)]
    [InlineData(ReleasePackageState.Approval)]
    [InlineData(ReleasePackageState.ProcessReview)]
    [InlineData(ReleasePackageState.Publishing)]
    [InlineData(ReleasePackageState.PublishFailed)]
    [InlineData(ReleasePackageState.Rejected)]
    public async Task NoIncompletePackageCanBecomeADesignSource(ReleasePackageState state)
    {
        var s = await CopyScenario.Create();
        var row = s.Item(BomKind.Standard, 6);
        var original = s.Package(1, ReleaseScope.StandardFormal, row);
        var ineligible = s.Package(2, ReleaseScope.StandardSupplement, row with { Quantity = 99 }) with { State = state };
        await s.Seed(original, ineligible);
        await Assert.ThrowsAsync<PdmRuleException>(() => s.Pin(ineligible, row.Kind));
        var preview = await s.Preview();
        Assert.Contains(original.Number, Assert.Single(preview.DesignSources));
    }

    [Theory]
    [InlineData("wrong-project")]
    [InlineData("wrong-kind")]
    [InlineData("outside-origin")]
    [InlineData("outside-source")]
    [InlineData("empty")]
    public async Task MalformedSnapshotsCannotReplaceValidDesignOrLeakIntoNormalCopy(string defect)
    {
        var s = await CopyScenario.Create();
        var row = s.Item(BomKind.Standard, 7);
        var original = s.Package(1, ReleaseScope.StandardFormal, row);
        var broken = s.Package(2, ReleaseScope.StandardSupplement, row) with
        {
            StandardBomSnapshot = defect switch
            {
                "wrong-project" => [row with { ProjectId = s.Target.Id }],
                "wrong-kind" => [row with { Kind = BomKind.Electrical }],
                "outside-origin" => [row with { OutsidePurchaseOrigin = new(row.Id, null, "repair", "维修", "售后", CopyScenario.Actor) }],
                "outside-source" => [row with { Source = "PlannedOutsidePurchase" }],
                _ => []
            }
        };
        await s.Seed(original, broken);
        var preview = await s.Preview();
        Assert.False(preview.CanExecute);
        await Assert.ThrowsAsync<PdmConflictException>(() => s.Execute(preview));
        var previous = await s.Pin(original, row.Kind);
        await Assert.ThrowsAsync<PdmRuleException>(() => s.Pin(broken, row.Kind, previous.Id));
        var recovered = await s.Preview();
        Assert.True(recovered.CanExecute);
        Assert.Contains(original.Number, Assert.Single(recovered.DesignSources));
    }
}
