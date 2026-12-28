using System.Diagnostics;
using System.Text.Json;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionPackageControlTests(ITestOutputHelper output) : IDisposable
{
    private readonly Guid company = Guid.NewGuid();
    private readonly InMemoryPdmRepository repository = new(TimeProvider.System);
    private readonly InMemoryProductionTrackingStore store = new(DateTimeOffset.MinValue);
    private ProductionTrackingService Service => new(repository, store, TimeProvider.System, new ProductionDrawingService(repository));
    private const string Actor = "admin";
    private const UserRole Role = UserRole.Administrator;
    private Project project = null!;
    private ReleasePackage package = null!;
    public void Dispose() => TenantContext.Clear();

    private async Task<ProductionTrackingRecord> Seed(int count = 2, bool longLead = false)
    {
        TenantContext.Set(new(Guid.NewGuid(), company, company, Actor, "Administrator", false, new HashSet<string>()));
        await ProductionTestAuthorization.EnableAsync(repository, company);
        var grants = await repository.GetRolePermissionsAsync(Role, default);
        await repository.SetRolePermissionsAsync("Administrator", grants.Concat(new[] {
            PermissionCodes.ProductionStatusView, PermissionCodes.ProductionTrackingManage,
            PermissionCodes.ProductionPackageCancel, PermissionCodes.ProductionFlowControl
        }).Distinct().ToArray(), default);
        project = await repository.CreateProjectAsync(new("PK-" + Guid.NewGuid().ToString("N"), "制造整包验收", Actor, "vault", "release"), Actor, default);
        var items = Enumerable.Range(1, count).Select(i => new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard,
            i, "PK-" + i, "验收件" + i, 10, "件", "钢", "MODEL-" + i, "B", true)).ToArray();
        package = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-PKG", ReleasePackageState.Published, null,
            "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
        { Scope = longLead ? ReleaseScope.NonStandardLongLead : ReleaseScope.NonStandardWithDrawing,
            RootDocumentId = longLead ? Guid.NewGuid() : null,
            NonStandardBomSnapshot = items, SelectedBomItemIds = items.Select(item => item.Id).ToArray() };
        await repository.CreateReleasePackageAsync(package, default);
        await Service.PublishedAsync(package.Id, default);
        return (await store.FindAsync(package.Id, default))!;
    }

    private Task<ProductionPackageImpact> Preview(string action) => Service.PreviewPackageControlAsync(package.Id,
        new(action), Actor, Role, default);
    private Task<ProductionTrackingRecord> Apply(ProductionTrackingRecord current, string action, string? disposition = null) =>
        Service.ControlPackageAsync(package.Id, new(action, current.RowVersion, Guid.NewGuid(), "现场核对", disposition), Actor, Role, default);
    private async Task<ProductionTrackingRecord> Change(ProductionTrackingRecord current, ProductionTrackingState state)
    {
        Assert.True(await store.SaveAsync(current with { State = state }, current.RowVersion, default));
        return (await store.FindAsync(package.Id, default))!;
    }
    private ProjectProcurementTrackingItem Supply(ProductionTrackingState state) =>
        ManufacturingProcurementTracking.Row(project, project, package, state.Lines[0], state, package.NonStandardBomSnapshot![0], null, null);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AllLinesCanBeCancelledBeforeReceiptWithoutErasingTheRelease(bool pause)
    {
        var initial = await Seed(21);
        var summary = (await Service.ListAsync(Actor, Role, default)).Single(p => p.Id == project.Id).Packages.Single();
        Assert.Contains("Offline", summary.AllowedPackageActions);
        Assert.Contains("Cancel", summary.AllowedPackageActions);
        if (pause) initial = await Apply(initial, "Pause");
        var impact = await Preview("Cancel");
        Assert.Empty(impact.Blockers);
        Assert.Equal(21, impact.LineCount);
        Assert.Equal(210, impact.RemainingQuantity);
        Assert.False(impact.RequiresDisposition);
        var input = new ControlProductionPackage("Cancel", impact.RowVersion, Guid.NewGuid(), "计划取消");
        var saved = await Service.ControlPackageAsync(package.Id, input, Actor, Role, default);
        Assert.Equal("已取消", ProductionTrackingRules.Status(saved.State));
        Assert.Null(saved.State.ReceivedAt);
        Assert.All(saved.State.Lines, line => Assert.Equal(0, ProductionTrackingRules.EffectiveDemand(saved.State, line)));
        Assert.True(Supply(saved.State).IsDemandCanceled);
        Assert.Equal(saved.RowVersion, (await Service.ControlPackageAsync(package.Id, input, Actor, Role, default)).RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.ControlPackageAsync(package.Id, input with { Reason = "另一请求" }, Actor, Role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.ReceiveAsync(package.Id, Guid.NewGuid(), Actor, Role, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(saved, "Reopen"));
        await Service.PublishedAsync(package.Id, default);
        Assert.Equal("Cancelled", (await store.FindAsync(package.Id, default))!.State.FlowStatus);
        Assert.Equal(21, (await repository.FindReleasePackageAsync(package.Id, default))!.NonStandardBomSnapshot!.Count);
    }

    [Fact]
    public async Task OfflineDoesNotFabricateSupplyOrResumeExistingPackageAndLotHolds()
    {
        var r = await Seed();
        var lot = new ProductionLot(Guid.NewGuid(), r.State.Lines[0].Id, "Self", 5, null, null, null, null, null, 0, Paused: true);
        r = await Change(r, r.State with { Lots = [lot], ReceivedAt = DateTimeOffset.UtcNow });
        var paused = await Apply(r, "Pause");
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.UpdateDeliveryAsync(package.Id,
            new(r.State.Lines[0].Id, "Urgent", DateOnly.FromDateTime(DateTime.Today), "测试", Guid.NewGuid()), Actor, Role, default));
        var offline = await Apply(paused, "Offline");
        var supply = Supply(offline.State);
        Assert.False(supply.IsFullyReceived);
        Assert.False(supply.IsDemandCanceled);
        Assert.Equal(10, supply.Quantity);
        Assert.Equal("线下执行", supply.Manufacturing!.Status);
        Assert.False(ProductionTrackingRules.Summary(offline.State).HasUnscheduledProduction);
        Assert.Equal("Offline", (await Service.FindAsync(package.Id, Actor, Role, default)).State.FlowStatus);
        var reopened = await Apply(offline, "Reopen");
        Assert.Equal("Paused", reopened.State.FlowStatus);
        var resumed = await Apply(reopened, "Resume");
        Assert.True(resumed.State.Lots.Single().Paused);
        Assert.Equal(4, resumed.State.PackageEvents.Count);
        Assert.All(resumed.State.PackageEvents, e => Assert.Equal("测试管理员", e.ActorName));
    }

    [Fact]
    public async Task CancelWithGoodsRequiresDispositionAndRetainsIssuedAndActualHistory()
    {
        var r = await Seed();
        var line = r.State.Lines[0];
        var lot = new ProductionLot(Guid.NewGuid(), line.Id, "External", 10, "模拟供应商", null, null, null, null, 0);
        var movements = new[] { "ExternalDelivered", "QualityReceived", "Pass", "Issue" }.Select(k =>
            new ProductionMovement(Guid.NewGuid(), Guid.NewGuid(), lot.Id, k, k == "Issue" ? 3 : 6, Actor, DateTimeOffset.UtcNow)).ToArray();
        r = await Change(r, r.State with { Lots = [lot], ReceivedAt = DateTimeOffset.UtcNow, Movements = movements });
        var preview = await Preview("Cancel");
        Assert.True(preview.RequiresDisposition);
        Assert.Equal(17, preview.RemainingQuantity);
        Assert.Equal(3, preview.IssuedQuantity);
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(r, "Cancel"));
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(r, "Offline"));
        var saved = await Apply(r, "Cancel", "已领保留，其余由仓库隔离");
        Assert.Equal(3, ProductionTrackingRules.EffectiveDemand(saved.State, line));
        Assert.Equal(3, Supply(saved.State).Manufacturing!.IssuedQuantity);
        Assert.Equal(movements.Select(m => m.Id), saved.State.Movements.Select(m => m.Id));
        Assert.Equal(17, saved.State.PackageEvents.Single().RemainingQuantity);
        Assert.Equal(10, saved.State.Lines[0].RequiredQuantity);
    }

    [Fact]
    public async Task ChangeDispositionBlocksCancellationButPermitsPause()
    {
        var r = await Seed();
        var lot = new ProductionLot(Guid.NewGuid(), r.State.Lines[0].Id, "Self", 5, null, null, null, null, null, 0, Frozen: true);
        r = await Change(r, r.State with { Lots = [lot], ReceivedAt = DateTimeOffset.UtcNow });
        var paused = await Apply(r, "Pause");
        Assert.NotEmpty((await Preview("Cancel")).Blockers);
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(paused, "Cancel", "说明"));
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(paused, "Offline", "说明"));
        Assert.Equal("Paused", (await store.FindAsync(package.Id, default))!.State.FlowStatus);
    }

    [Fact]
    public async Task PreviewVersionGuardsAgainstStaleRequestsAndAbortedOperations()
    {
        var r = await Seed();
        var p = await Preview("Offline");
        var request = new ControlProductionPackage("Offline", p.RowVersion, Guid.NewGuid(), "改线下");
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.ControlPackageAsync(package.Id, request with { Reason = " " }, Actor, Role, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service.ControlPackageAsync(package.Id, request, Actor, Role, new CancellationToken(true)));
        var paused = await Apply(r, "Pause");
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.ControlPackageAsync(package.Id, request, Actor, Role, default));
        Assert.Single((await store.FindAsync(package.Id, default))!.State.PackageEvents);
        Assert.Equal("Paused", paused.State.FlowStatus);
    }

    [Fact]
    public async Task DelayedReductionCannotCommitAnOutdatedCancellation()
    {
        var current = await Seed(1);
        var preview = await Preview("Cancel");
        var item = package.NonStandardBomSnapshot![0];
        var reduction = package with
        {
            Id = Guid.NewGuid(), Number = "RP-REDUCE", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = package.PublishedAt!.Value.AddMinutes(1),
            NonStandardBomSnapshot = [item with { Quantity = 4 }]
        };
        await repository.CreateReleasePackageAsync(reduction, default);
        Assert.Equal(10, preview.RemainingQuantity);
        await Assert.ThrowsAsync<PdmConflictException>(() => Apply(current, "Cancel"));
        Assert.Equal(4, (await Preview("Cancel")).RemainingQuantity);
        Assert.Empty((await store.FindAsync(package.Id, default))!.State.PackageEvents);
    }

    [Theory]
    [InlineData("Offline")]
    [InlineData("Cancel")]
    [InlineData("Pause")]
    public async Task SupplementAndRevisionNeverBringBackClosedDemand(string action)
    {
        var current = await Seed(1);
        await Apply(current, action);
        var item = package.NonStandardBomSnapshot![0];
        var supplement = package with
        {
            Id = Guid.NewGuid(), Number = "RP-EXTRA", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = package.PublishedAt!.Value.AddMinutes(1),
            NonStandardBomSnapshot = [item with { Quantity = 12, Revision = "C" }]
        };
        await repository.CreateReleasePackageAsync(supplement, default);
        await Service.PublishedAsync(supplement.Id, default);
        await Service.PublishedAsync(package.Id, default);
        var saved = (await store.FindAsync(package.Id, default))!.State;
        Assert.Equal(current.State.ReleasePackageId, saved.ReleasePackageId);
        Assert.Equal(action switch { "Pause" => "Paused", "Cancel" => "Cancelled", _ => "Offline" }, saved.FlowStatus);
        Assert.Equal(action == "Cancel" ? 0 : 10, ProductionTrackingRules.EffectiveDemand(saved, saved.Lines[0]));
        var extra = (await store.FindAsync(supplement.Id, default))!.State;
        Assert.Equal("Active", extra.FlowStatus);
        Assert.Equal(2, Assert.Single(extra.Lines).RequiredQuantity);
    }

    [Fact]
    public async Task NewOfflineRevisionDoesNotMoveActiveDemandOrPermitOldVersionAssignment()
    {
        await Seed(1);
        var old = await Service.ReceiveAsync(package.Id, Guid.NewGuid(), Actor, Role, default);
        var item = package.NonStandardBomSnapshot![0];
        var at = package.PublishedAt!.Value.AddMinutes(1);
        Assert.True(await store.AppendTrackingSettingAsync(company, new(false, 1, at, Actor), default));
        var change = package with
        {
            Id = Guid.NewGuid(), Number = "RP-OFF", Scope = ReleaseScope.NonStandardSupplement, PublishedAt = at,
            NonStandardBomSnapshot = [item with { Quantity = 12, Revision = "C" }]
        };
        await repository.CreateReleasePackageAsync(change, default);
        await Service.PublishedAsync(change.Id, default);
        var next = (await store.FindAsync(change.Id, default))!;
        Assert.Equal("Offline", next.State.FlowStatus);
        Assert.Equal(2, Assert.Single(next.State.Lines).RequiredQuantity);
        var prior = (await store.FindAsync(package.Id, default))!.State;
        Assert.Equal(10, ProductionTrackingRules.EffectiveDemand(prior, prior.Lines.Single()));
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.AssignAsync(package.Id,
            new(old.State.Lines.Single().Id, "Self", 2, null, null, null, Guid.NewGuid()), Actor, Role, default));
        await Service.ControlPackageAsync(change.Id, new("Reopen", next.RowVersion, Guid.NewGuid(), "启用新版"), Actor, Role, default);
        await Service.PublishedAsync(change.Id, default);
        await Service.PublishedAsync(change.Id, default);
        Assert.Equal(12, (await store.FindAsync(change.Id, default))!.State.Lines.Single().RequiredQuantity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LongLeadCreditAndDrawingBindingUseOnlyEarlierReleasesOfTheSameRoot(bool sameRoot)
    {
        var current = await Seed(1, true);
        await Apply(current, "Offline");
        var formal = package with
        {
            Id = Guid.NewGuid(), Number = "RP-FORMAL", Scope = ReleaseScope.NonStandardWithDrawing,
            PublishedAt = package.PublishedAt!.Value.AddMinutes(1),
            RootDocumentId = sameRoot ? package.RootDocumentId : Guid.NewGuid()
        };
        await repository.CreateReleasePackageAsync(formal, default);
        await Service.PublishedAsync(formal.Id, default);
        var early = (await store.FindAsync(package.Id, default))!.State;
        Assert.Equal(sameRoot ? formal.Id : (Guid?)null, early.FormalReleasePackageId);
        Assert.Equal(sameRoot ? 0 : 10, (await store.FindAsync(formal.Id, default))!.State.Lines.Sum(l => l.RequiredQuantity));
    }

    [Fact]
    public async Task FullyIssuedPackageHasNoFurtherActions()
    {
        var r = await Seed(1);
        var lot = new ProductionLot(Guid.NewGuid(), r.State.Lines[0].Id, "Self", 10, null, null, null, null, null, 0);
        r = await Change(r, r.State with { Lots = [lot], ReceivedAt = DateTimeOffset.UtcNow,
            Movements = [new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, "Issue", 10, Actor, DateTimeOffset.UtcNow)] });
        Assert.Empty((await Service.ListAsync(Actor, Role, default)).Single(p => p.Id == project.Id).Packages.Single().AllowedPackageActions);
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(r, "Pause"));
        await Assert.ThrowsAsync<PdmRuleException>(() => Apply(r, "Cancel", "已领用"));
    }

    [Fact]
    public async Task PackagePreviewAndSubmitUseOneVersionAcrossOneHundredLines()
    {
        var r = await Seed(100);
        var lots = r.State.Lines.Select(l => new ProductionLot(Guid.NewGuid(), l.Id, "Self", 10, null, null, null, null, null, 0)).ToArray();
        r = await Change(r, r.State with { Lots = lots, ReceivedAt = DateTimeOffset.UtcNow });
        var bytes = JsonSerializer.SerializeToUtf8Bytes(r).Length;
        await Preview("Pause");
        var watch = Stopwatch.StartNew();
        var preview = await Preview("Pause");
        var before = watch.Elapsed.TotalMilliseconds;
        var result = await Apply(r, "Pause");
        var total = watch.Elapsed.TotalMilliseconds;
        Assert.Equal(1000, preview.RemainingQuantity);
        Assert.Equal(100, result.State.Lots.Count);
        Assert.Equal(1 + r.RowVersion, result.RowVersion);
        output.WriteLine($"内存仓储预热一次，100行100批次，{bytes}字节，预览{before:F1}ms，提交{total - before:F1}ms，总耗时{total:F1}ms。");
    }
}
