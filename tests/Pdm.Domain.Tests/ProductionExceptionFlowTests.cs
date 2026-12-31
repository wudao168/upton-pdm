using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionExceptionFlowTests : IDisposable
{
    private readonly Guid company = Guid.NewGuid();
    private readonly InMemoryPdmRepository repository = new(TimeProvider.System);
    private readonly InMemoryProductionTrackingStore store = new(DateTimeOffset.UtcNow.AddMinutes(-1));
    private readonly ProductionWorkstation station = new(Guid.NewGuid(), "模拟综合工位", "CNC组", true);
    private ProductionTrackingService Service => new(repository, store, TimeProvider.System, new ProductionDrawingService(repository));
    private ProductionScanService Scan => new(repository, store, TimeProvider.System);
    private Guid releaseId;
    private Guid lotId;
    public ProductionExceptionFlowTests() => TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false,
        new HashSet<string> { PermissionCodes.ProductionScanManage }));
    public void Dispose() => TenantContext.Clear();

    public static IEnumerable<object[]> EveryStage()
    {
        foreach (var mode in new[] { "DepartmentHandover", "ResourceOperations" })
        foreach (var route in new[] { "Self", "External" })
        {
            var sources = route == "External" ? new[] { "Assigned", "ExternalDelivered", "QualityReceived", "Pass", "Rework" }
                : mode == "DepartmentHandover" ? ["Assigned", "ProductionReceived", "MachiningReceived", "PackingStarted", "QualityReceived", "Pass", "Rework"]
                : new[] { "Assigned", "ProductionReceived", "Start", "MachiningCompleted", "PackingStarted", "Packed", "QualityReceived", "Pass", "Rework", "OutsideSent" };
            foreach (var source in sources) yield return [route, mode, source];
        }
    }

    private async Task<ProductionTrackingRecord> Create(string route, string mode, decimal assigned = 10, string unit = "件")
    {
        await ProductionTestAuthorization.EnableAsync(repository, company);
        var project = await repository.CreateProjectAsync(new("EX-" + Guid.NewGuid().ToString("N"), "制造异常全流程模拟", "admin", "vault", "release"), "admin", default);
        var item = new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard, 1, "EX-001", "模拟件", 10, unit, "钢", "EX-MODEL", "B", true);
        var package = new ReleasePackage(Guid.NewGuid(), project.Id, "EX-RP", ReleasePackageState.Published, null, "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
            { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = [item], SelectedBomItemIds = [item.Id] };
        await repository.CreateReleasePackageAsync(package, default);
        await store.SaveScanCatalogAsync(new(company, [station], ProductionFlowRules.Posts.Keys.Select(post =>
            new ProductionPostBinding(Guid.NewGuid(), "Role", "Administrator", post, [station.Id], true)).ToArray())
            { FlowMode = mode, ControlRoleCodes = ["Administrator"] }, 0, default);
        releaseId = package.Id;
        var record = await Service.ReceiveAsync(releaseId, Guid.NewGuid(), "admin", UserRole.Administrator, default);
        record = await Service.AssignAsync(releaseId, new(record.State.Lines[0].Id, route, assigned,
            route == "External" ? "模拟供应商" : null, "模拟负责人", DateOnly.FromDateTime(DateTime.UtcNow), Guid.NewGuid()), "admin", UserRole.Administrator, default);
        lotId = record.State.Lots[0].Id;
        if (route == "Self" && mode == "ResourceOperations")
        {
            var date = DateOnly.FromDateTime(DateTime.UtcNow);
            await store.SaveCapacityAsync(new(company, [new("CNC组", date, 8)]), 0, default);
            await Move("ProductionReceived", assigned);
            await Service.ScheduleAsync(releaseId, new(lotId, [new("CNC组", date, 1)], date, Guid.NewGuid()), "admin", UserRole.Administrator, default);
            // 测试从未签收环节开始；排程仅作为旧资源组模式的现有前置设置。
            record = await Read();
            record = record with { State = record.State with { Movements = record.State.Movements.Where(m => m.Kind != "ProductionReceived").ToArray() } };
            Assert.True(await store.SaveAsync(record, record.RowVersion, default));
        }
        return await Read();
    }

    private Task<ProductionTrackingRecord> Read() => Service.FindAsync(releaseId, "admin", UserRole.Administrator, default);
    private async Task<ProductionTrackingRecord> Move(string kind, decimal quantity, string? source = null, Guid? request = null, Guid? workstationId = null)
    {
        var record = await Service.RecordAsync(releaseId, new(lotId, kind, quantity, request ?? Guid.NewGuid(),
            "模拟异常：已隔离并登记实物去向", kind == "Issue" ? "模拟领用人" : null,
            ProductionDepartmentFlow.IsControl(kind) ? null : workstationId ?? station.Id, source), "admin", UserRole.Administrator, default);
        CheckConservation(record.State);
        return record;
    }

    private static void CheckConservation(ProductionTrackingState state)
    {
        foreach (var lot in state.Lots)
        {
            decimal Sum(string kind) => ProductionFlowRules.Total(state, lot, kind);
            var pools = ProductionQuantityFlow.Pools(state, lot);
            Assert.All(pools, p => Assert.InRange(p.PausedQuantity, 0, p.Quantity));
            Assert.Equal(lot.Quantity, pools.Sum(p => p.Quantity) + Sum("Issue") + Sum("Scrap") + Sum("TaskCancelled") + Sum("Cancelled") + Sum("Transferred"));
            Assert.True(ProductionQuantityFlow.Qualified(state, lot) >= Sum("Issue"));
        }
    }

    private async Task Reach(string source)
    {
        var record = await Read();
        var steps = ProductionQuantityFlow.Steps(record.State, record.State.Lots.Single(l => l.Id == lotId));
        var target = source == "Rework" ? "QualityReceived" : source == "OutsideSent" ? "MachiningCompleted" : source;
        foreach (var step in steps.Take(Array.IndexOf(steps, target) + 1)) await Move(step, 10);
        if (source == "Rework") await Move("Rework", 10);
        if (source == "OutsideSent") await Move("OutsideSent", 10);
    }

    private async Task FinishAvailable()
    {
        for (var count = 0; count < 30; count++)
        {
            var record = await Read();
            var context = await Scan.ActionsAsync(record.State, "admin", UserRole.Administrator, default);
            var action = context.Actions.FirstOrDefault(a => a.LotId == lotId && a.Post != "Control" && a.Kind is not ("Trace" or "Scrap" or "Rework" or "OutsideSent"));
            if (action is null) return;
            await Move(action.Kind, action.RemainingQuantity, action.SourceKind, workstationId: action.WorkstationId);
        }
        Assert.Fail("正常流转未能在有限步骤内结束。");
    }

    [Theory]
    [MemberData(nameof(EveryStage))]
    public async Task EveryStageSupportsPartialPauseCancelScrapResumeAndReplacementWithoutQuantityLoss(string route, string mode, string source)
    {
        await Create(route, mode);
        await Reach(source);
        await Move("Pause", 5, source);
        var cancelled = await Move("TaskCancelled", 2, source);
        Assert.Equal(2, cancelled.State.Movements.Last().CancelledPauseQuantity);
        Assert.Equal(3, ProductionQuantityFlow.Held(cancelled.State, cancelled.State.Lots[0], source));
        await Move("StageScrap", 2, source);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("StageScrap", 99, source));
        await FinishAvailable();
        var paused = await Read();
        Assert.Equal(3, ProductionTrackingRules.Issued(paused.State, paused.State.Lines[0].Id));
        Assert.Equal(3, ProductionQuantityFlow.Paused(paused.State, paused.State.Lots[0]));
        await Move("Resume", 2, source);
        await FinishAvailable();
        await Move("Resume", 1, source);
        await FinishAvailable();
        var shortfall = await Read();
        var line = shortfall.State.Lines[0];
        Assert.Equal(10, ProductionTrackingRules.EffectiveDemand(shortfall.State, line));
        Assert.Equal(6, ProductionTrackingRules.Issued(shortfall.State, line.Id));
        Assert.Equal(4, ProductionTrackingRules.Unassigned(shortfall.State, line));
        Assert.Equal("数量不足，待补齐", ProductionTrackingRules.Status(shortfall.State));
        Assert.Equal("数量不足，待补齐", ProductionTrackingRules.Status(route == "Self"
            ? ProductionTrackingRules.SelfProduction(shortfall.State)! : ProductionTrackingRules.ExternalProduction(shortfall.State)!));
        var replacement = await Service.AssignAsync(releaseId, new(line.Id, "External", 4, "补货供应商", "供应链", DateOnly.FromDateTime(DateTime.UtcNow), Guid.NewGuid()), "admin", UserRole.Administrator, default);
        lotId = replacement.State.Lots.Last().Id;
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.AssignAsync(releaseId, new(line.Id, "Self", 1, null, null, null, Guid.NewGuid()), "admin", UserRole.Administrator, default));
        await FinishAvailable();
        var finished = await Read();
        Assert.Equal(10, ProductionTrackingRules.Issued(finished.State, line.Id));
        Assert.Equal(10, ProductionTrackingRules.Qualified(finished.State, line.Id));
        Assert.Equal(0, ProductionTrackingRules.Unassigned(finished.State, line));
        Assert.Equal(mode == "DepartmentHandover" && finished.State.Lots.All(l => l.Route == "Self") ? "领料完成" : "已完结", ProductionTrackingRules.Status(finished.State));
        foreach (var view in new[] { ProductionTrackingRules.SelfProduction(finished.State), ProductionTrackingRules.ExternalProduction(finished.State) }.OfType<ProductionTrackingState>())
            Assert.Equal(ProductionTrackingRules.EffectiveDemand(view, view.Lines[0]), ProductionTrackingRules.Issued(view, line.Id));
    }

    [Theory]
    [InlineData("Self")]
    [InlineData("External")]
    public async Task DemandCancellationReducesOnlyDemandAndDoesNotConsumeUnallocatedQuantityTwice(string route)
    {
        var record = await Create(route, "DepartmentHandover", 6);
        await Move("Cancelled", 2, "Assigned");
        await FinishAvailable();
        record = await Read();
        var line = record.State.Lines[0];
        Assert.Equal(8, ProductionTrackingRules.EffectiveDemand(record.State, line));
        Assert.Equal(4, ProductionTrackingRules.Unassigned(record.State, line));
        record = await Service.AssignAsync(releaseId, new(line.Id, "External", 4, "补充供应商", null, DateOnly.FromDateTime(DateTime.UtcNow), Guid.NewGuid()), "admin", UserRole.Administrator, default);
        lotId = record.State.Lots.Last().Id;
        await FinishAvailable();
        record = await Read();
        Assert.Equal(8, ProductionTrackingRules.Issued(record.State, line.Id));
        Assert.Equal(1, ProductionTrackingRules.IssuedLines(record.State));
    }

    [Theory]
    [MemberData(nameof(EveryStage))]
    public async Task DemandCanBePartiallyCancelledAtEveryStageWithoutCancellingCompletedDelivery(string route, string mode, string source)
    {
        await Create(route, mode);
        await Reach(source);
        await Move("Pause", 10, source);
        var partial = await Move("Cancelled", 2, source);
        Assert.Equal(2, partial.State.Movements.Last().CancelledPauseQuantity);
        Assert.Equal(8, ProductionQuantityFlow.Paused(partial.State, partial.State.Lots[0]));
        Assert.True(partial.State.Lots[0].Paused);
        Assert.DoesNotContain(partial.State.Movements, m => m.Kind == "Resume");
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Resume", 9, source));
        await Move("Resume", 8, source);
        await FinishAvailable();
        var record = await Read();
        Assert.Equal(8, ProductionTrackingRules.EffectiveDemand(record.State, record.State.Lines[0]));
        Assert.Equal(8, ProductionTrackingRules.Issued(record.State, record.State.Lines[0].Id));
        Assert.Equal(0, ProductionTrackingRules.Unassigned(record.State, record.State.Lines[0]));
        Assert.Equal("变更已结案", ProductionTrackingRules.Status(record.State));
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("StageScrap", 1, "Issue"));
    }

    [Fact]
    public async Task HistoricalCancellationsDoNotConsumePausedStockAndIssuedStockCannotBeCancelled()
    {
        await Create("External", "DepartmentHandover");
        await Reach("Pass");
        await Move("Issue", 4);
        await Move("Pause", 3, "Pass");
        var current = await Move("Cancelled", 2, "Pass");
        var legacy = current.State with { Movements = current.State.Movements.Select(m => m with { CancelledPauseQuantity = 0 }).ToArray() };
        Assert.Equal(3, ProductionQuantityFlow.Paused(legacy, legacy.Lots[0]));
        Assert.Equal(1, ProductionQuantityFlow.Paused(current.State, current.State.Lots[0]));
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Cancelled", 5, "Pass"));
        var cancelled = await Move("Cancelled", 4, "Pass");
        var line = cancelled.State.Lines[0];
        Assert.Equal(1, cancelled.State.Movements.Last().CancelledPauseQuantity);
        Assert.Equal(0, ProductionQuantityFlow.Paused(cancelled.State, cancelled.State.Lots[0]));
        Assert.Equal(4, ProductionTrackingRules.Issued(cancelled.State, line.Id));
        Assert.Equal(4, ProductionTrackingRules.EffectiveDemand(cancelled.State, line));
        Assert.Equal(10, ProductionTrackingRules.Total(cancelled.State, lotId, "Pass"));
        Assert.Equal(4, ProductionTrackingRules.Qualified(cancelled.State, line.Id));
        Assert.DoesNotContain(cancelled.State.Movements, m => m.Kind == "Resume");
    }

    [Fact]
    public async Task LegacyPauseCanCancelWithoutResumingAndLaterNewHoldsAreIndependent()
    {
        var current = await Create("External", "DepartmentHandover");
        var old = current.State with { Lots = [current.State.Lots[0] with { Paused = true }],
            Movements = [.. current.State.Movements, new(Guid.NewGuid(), Guid.NewGuid(), lotId, "Pause", 10, "admin", DateTimeOffset.UtcNow)] };
        Assert.True(await store.SaveAsync(current with { State = old }, current.RowVersion, default));
        var partial = await Move("TaskCancelled", 3, "Assigned");
        Assert.True(partial.State.Lots[0].Paused);
        Assert.Equal(7, ProductionQuantityFlow.Paused(partial.State, partial.State.Lots[0]));
        Assert.Equal(3, partial.State.Movements.Last().CancelledPauseQuantity);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Resume", 5));
        await Move("Resume", 7);
        var held = await Move("Pause", 2, "Assigned");
        Assert.Equal(2, ProductionQuantityFlow.Paused(held.State, held.State.Lots[0]));
    }

    [Fact]
    public async Task MixedStagePauseOnlyBlocksSelectedStageAndFrozenLotsStillPermitControlledDisposal()
    {
        await Create("External", "DepartmentHandover");
        await Move("ExternalDelivered", 6);
        await Move("QualityReceived", 4);
        await Move("Pass", 2);
        await Move("Pause", 2, "Assigned");
        await Move("Pause", 1, "Pass");
        await Move("Issue", 1);
        var record = await Read();
        Assert.Equal(2, ProductionFlowRules.Remaining(record.State, record.State.Lots[0], "ExternalDelivered"));
        Assert.Equal(2, ProductionFlowRules.Remaining(record.State, record.State.Lots[0], "Pass"));
        Assert.Equal(0, ProductionFlowRules.Remaining(record.State, record.State.Lots[0], "Issue"));
        record = record with { State = record.State with { Lots = [record.State.Lots[0] with { Frozen = true }] } };
        Assert.True(await store.SaveAsync(record, record.RowVersion, default));
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("Pass", 1));
        await Move("StageScrap", 1, "ExternalDelivered");
        await Move("Resume", 1, "Pass");
        CheckConservation((await Read()).State);
    }

    [Fact]
    public async Task FrozenChangeCanConsumeHeldStockDuringPackagePauseWithoutReopeningProduction()
    {
        await Create("External", "DepartmentHandover");
        await Move("ExternalDelivered", 6);
        await Move("QualityReceived", 4);
        await Move("Pass", 2);
        await Move("Issue", 1);
        await Move("Pause", 2, "Assigned");
        await Move("Pause", 1, "Pass");
        var original = (await repository.FindReleasePackageAsync(releaseId, default))!;
        var changed = original with
        {
            Id = Guid.NewGuid(), Number = "EX-REDUCE", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = original.PublishedAt!.Value.AddMinutes(1),
            NonStandardBomSnapshot = [original.NonStandardBomSnapshot[0] with { Quantity = 6 }]
        };
        await repository.CreateReleasePackageAsync(changed, default);
        var frozen = await Read();
        Assert.True(frozen.State.Lots[0].Frozen);
        Assert.True(await store.SaveAsync(frozen with { State = frozen.State with { FlowStatus = "Paused" } }, frozen.RowVersion, default));
        var request = new ResolveProductionRevision(lotId, changed.Id, "CancelRemaining", "退回三件暂停件及一件在制品", Guid.NewGuid(), 4);
        var resolved = await Service.ResolveRevisionAsync(releaseId, request, "admin", UserRole.Administrator, default);
        Assert.Equal("Paused", resolved.State.FlowStatus);
        Assert.False(resolved.State.Lots[0].Frozen);
        Assert.Equal(3, resolved.State.Movements.Sum(m => m.CancelledPauseQuantity));
        Assert.Equal(4, ProductionTrackingRules.Total(resolved.State, lotId, "Cancelled"));
        Assert.Equal(0, ProductionQuantityFlow.Paused(resolved.State, resolved.State.Lots[0]));
        Assert.Equal(1, ProductionTrackingRules.Total(resolved.State, lotId, "Issue"));
        Assert.Equal(1, ProductionTrackingRules.Qualified(resolved.State, resolved.State.Lines[0].Id));
        Assert.DoesNotContain(resolved.State.Movements, m => m.Kind == "Resume");
        CheckConservation(resolved.State);
        var inactive = await Assert.ThrowsAsync<ProductionMovementInactiveException>(() => Move("ExternalDelivered", 1));
        Assert.Equal("Paused", inactive.FlowStatus);
        Assert.Equal(resolved.RowVersion, (await Service.ResolveRevisionAsync(releaseId, request, "admin", UserRole.Administrator, default)).RowVersion);
        Assert.True(await store.SaveAsync(resolved with { State = resolved.State with { FlowStatus = "Active" } }, resolved.RowVersion, default));
        await FinishAvailable();
        Assert.Equal(6, ProductionTrackingRules.Total((await Read()).State, lotId, "Issue"));
    }

    [Theory]
    [InlineData("Offline", "Active")]
    [InlineData("Cancelled", "Active")]
    [InlineData("Active", "Offline")]
    [InlineData("Active", "Paused")]
    [InlineData("Active", "Cancelled")]
    public async Task FrozenTransferHonorsStatusOnBothPackages(string oldStatus, string newStatus)
    {
        await Create("Self", "DepartmentHandover");
        var original = (await repository.FindReleasePackageAsync(releaseId, default))!;
        var changed = original with
        {
            Id = Guid.NewGuid(), Number = "EX-TRANSFER", Scope = ReleaseScope.NonStandardSupplement,
            PublishedAt = original.PublishedAt!.Value.AddMinutes(1),
            NonStandardBomSnapshot = [original.NonStandardBomSnapshot[0] with { Revision = "C" }]
        };
        await repository.CreateReleasePackageAsync(changed, default);
        var target = await Service.ReceiveAsync(changed.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default);
        var frozen = await Read();
        Assert.True(frozen.State.Lots[0].Frozen);
        Assert.True(await store.SaveAsync(frozen with { State = frozen.State with { FlowStatus = oldStatus } }, frozen.RowVersion, default));
        Assert.True(await store.SaveAsync(target with { State = target.State with { FlowStatus = newStatus } }, target.RowVersion, default));
        var request = new ResolveProductionRevision(lotId, changed.Id, "TransferNew", "转入新版", Guid.NewGuid());
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.ResolveRevisionAsync(releaseId, request, "admin", UserRole.Administrator, default));
        Assert.Empty((await Read()).State.RevisionDecisions);
        Assert.Empty((await store.FindAsync(changed.Id, default))!.State.RevisionDecisions);
    }

    [Fact]
    public async Task CancelledLotCannotBeScheduledAgainAfterCapacityIsReleased()
    {
        await Create("Self", "ResourceOperations");
        await Move("ProductionReceived", 10);
        await Move("Pause", 10, "ProductionReceived");
        var record = await Move("TaskCancelled", 10, "ProductionReceived");
        Assert.Empty(record.State.Lots[0].Schedule);
        var date = DateOnly.FromDateTime(DateTime.UtcNow);
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.ScheduleAsync(releaseId,
            new(lotId, [new("CNC组", date, 1)], date, Guid.NewGuid()), "admin", UserRole.Administrator, default));
    }

    [Theory]
    [InlineData("Paused")]
    [InlineData("Offline")]
    [InlineData("Cancelled")]
    public async Task AcceptedMovementCanBeReconciledAfterPackageStopsWithoutNewWork(string status)
    {
        await Create("Self", "DepartmentHandover");
        var moved = Guid.NewGuid();
        var paused = Guid.NewGuid();
        await Move("ProductionReceived", 5, request: moved);
        var prior = await Move("Pause", 2, "ProductionReceived", paused);
        Assert.True(await store.SaveAsync(prior with { State = prior.State with { FlowStatus = status } }, prior.RowVersion, default));
        var locked = await Read();
        var confirmed = await Move("ProductionReceived", 5, request: moved);
        Assert.Equal(locked.RowVersion, confirmed.RowVersion);
        Assert.Equal(locked.RowVersion, (await Move("Pause", 2, "ProductionReceived", paused)).RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("ProductionReceived", 4, request: moved));
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("Pause", 2, "Assigned", paused));
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("ProductionReceived", 5, request: moved, workstationId: Guid.NewGuid()));
        var stopped = await Assert.ThrowsAsync<ProductionMovementInactiveException>(() => Move("ProductionReceived", 1));
        Assert.Equal(status, stopped.FlowStatus);
        var saved = await Read();
        Assert.Equal(locked.RowVersion, saved.RowVersion);
        Assert.Equal(locked.State.Movements.Select(m => m.Id), saved.State.Movements.Select(m => m.Id));
    }

    [Theory]
    [InlineData("Paused", 1)]
    [InlineData("Offline", 0)]
    [InlineData("Cancelled", 0)]
    public async Task StoppedPackagesProtectExistingDetailsAndRejectStaleProductionRequests(string status, int hours)
    {
        var record = await Create("Self", "ResourceOperations");
        var lineId = record.State.Lines[0].Id;
        const UserRole role = UserRole.Administrator;
        const string actor = "admin";
        var date = DateOnly.FromDateTime(DateTime.UtcNow);
        var state = record.State with { FlowStatus = status };
        Assert.True(await store.SaveAsync(record with { State = state }, record.RowVersion, default));
        var blocked = await Read();
        async Task Blocked(Func<Task> action)
        {
            var ex = await Assert.ThrowsAsync<PdmRuleException>(action);
            Assert.Equal(ProductionTrackingRules.InactiveHint(state), ex.Message);
        }
        var actions = await Service.ActionsAsync(releaseId, actor, role, default);
        Assert.Empty(actions.Actions);
        Assert.False(actions.CanControl);
        Assert.False(actions.CanPrintLabels);
        Assert.Equal(ProductionTrackingRules.InactiveHint(state), actions.Hint);
        Assert.Empty((await Service.BatchControlActionsAsync(releaseId, actor, role, default)).Actions);
        Assert.Equal(0, ProductionQuantityFlow.Remaining(state, state.Lots[0], "ProductionReceived"));
        Assert.Equal(0, ProductionQuantityFlow.ControlRemaining(state, state.Lots[0], "Cancelled", "Assigned"));
        await Blocked(() => Service.ResolveScanAsync($"UPLM-PRODUCTION|{releaseId:N}|{lotId:N}", actor, role, default));
        await Blocked(() => Service.ReceiveAsync(releaseId, Guid.NewGuid(), actor, role, default));
        await Blocked(() => Service.AssignAsync(releaseId, new(lineId, "Self", 1, null, null, null, Guid.NewGuid()), actor, role, default));
        await Blocked(() => Service.BatchAllocateAsync(releaseId, new([lineId], "Self", null, null, null, "重新分配",
            Guid.NewGuid(), blocked.RowVersion), actor, role, default));
        await Blocked(() => Service.UpdateAllocationAsync(releaseId, new(lotId, "Self", 1, null, null, null, "调整",
            Guid.NewGuid(), blocked.RowVersion), actor, role, default));
        await Blocked(() => Service.ScheduleAsync(releaseId, new(lotId, [new("CNC组", date, 1)], date, Guid.NewGuid()), actor, role, default));
        await Blocked(() => Service.UpdateLotPromiseAsync(releaseId, new(lotId, date, "调整", Guid.NewGuid()), actor, role, default));
        await Blocked(() => Service.UpdateDeliveryAsync(releaseId, new(lineId, "Urgent", date, "调整", Guid.NewGuid()), actor, role, default));
        foreach (var kind in new[] { "ProductionReceived", "Cancelled" })
        {
            var error = await Assert.ThrowsAsync<ProductionMovementInactiveException>(() =>
                Move(kind, 1, kind == "Cancelled" ? "Assigned" : null));
            Assert.Equal(status, error.FlowStatus);
            Assert.Equal(ProductionTrackingRules.InactiveHint(state), error.Message);
        }
        await Blocked(() => Service.BatchControlsAsync(releaseId, new("Cancelled", [new(lotId, "Assigned", 1)], "退回",
            Guid.NewGuid(), blocked.RowVersion), actor, role, default));
        await Blocked(() => Service.CancelUnassignedDemandAsync(releaseId, new(lineId, 1, "退回", Guid.NewGuid()), actor, role, default));
        Assert.Equal(hours, (await Service.CapacityAsync(actor, role, default)).Usage.Single().CommittedHours);
        Assert.Equal(blocked.RowVersion, (await Read()).RowVersion);
    }

    [Fact]
    public async Task LegacyWholeLotPauseCanBeResumedBeforeUsingPartialControls()
    {
        var record = await Create("External", "DepartmentHandover");
        record = record with { State = record.State with { Lots = [record.State.Lots[0] with { Paused = true }],
            Movements = record.State.Movements.Append(new ProductionMovement(Guid.NewGuid(), Guid.NewGuid(), lotId, "Pause", 10, "admin", DateTimeOffset.UtcNow, "历史暂停")).ToArray() } };
        Assert.True(await store.SaveAsync(record, record.RowVersion, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Resume", 2));
        await Move("Resume", 10);
        await Move("Pause", 2, "Assigned");
        await FinishAvailable();
        Assert.Equal(8, ProductionTrackingRules.Issued((await Read()).State, record.State.Lines[0].Id));
    }

    [Theory]
    [InlineData("DepartmentHandover")]
    [InlineData("ResourceOperations")]
    public async Task FullyScrappedDemandCanBeCancelledWithoutRemovingScrapHistory(string mode)
    {
        var record = await Create("External", mode);
        await Move("StageScrap", 10, "Assigned");
        var input = new CancelUnassignedProductionDemand(record.State.Lines[0].Id, 10, "项目取消，不再补货", Guid.NewGuid());
        record = await Service.CancelUnassignedDemandAsync(releaseId, input, "admin", UserRole.Administrator, default);
        Assert.Equal(10, ProductionTrackingRules.Total(record.State, lotId, "Scrap"));
        Assert.Equal(0, ProductionTrackingRules.EffectiveDemand(record.State, record.State.Lines[0]));
        Assert.Equal(0, ProductionTrackingRules.Unassigned(record.State, record.State.Lines[0]));
        Assert.Equal("变更已结案", ProductionTrackingRules.Status(record.State));
        Assert.Equal(record.RowVersion, (await Service.CancelUnassignedDemandAsync(releaseId, input, "admin", UserRole.Administrator, default)).RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.CancelUnassignedDemandAsync(releaseId, input with { Quantity = 9 }, "admin", UserRole.Administrator, default));
        CheckConservation(record.State);
    }

    [Theory]
    [InlineData("DepartmentHandover")]
    [InlineData("ResourceOperations")]
    public async Task AllocationAndDemandCancellationRejectFractionalPiecesWithoutChangingHistory(string mode)
    {
        var record = await Create("External", mode, 6);
        var lineId = record.State.Lines.Single().Id;
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.AssignAsync(releaseId,
            new(lineId, "Self", 1.5m, null, null, null, Guid.NewGuid()), "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.UpdateAllocationAsync(releaseId,
            new(lotId, "Self", 5.5m, null, null, null, null, Guid.NewGuid(), record.RowVersion), "admin", UserRole.Administrator, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.CancelUnassignedDemandAsync(releaseId,
            new(lineId, .5m, "减量", Guid.NewGuid()), "admin", UserRole.Administrator, default));
        var unchanged = await Read();
        Assert.Equal(record.RowVersion, unchanged.RowVersion);
        Assert.Equal(6, unchanged.State.Lots.Single().Quantity);
        Assert.Empty(unchanged.State.DemandCancellations);
        var corrected = await Service.AssignAsync(releaseId,
            new(lineId, "Self", 4, null, null, null, Guid.NewGuid()), "admin", UserRole.Administrator, default);
        Assert.Equal(0, ProductionTrackingRules.Unassigned(corrected.State, corrected.State.Lines.Single()));
    }

    [Fact]
    public async Task BatchAllocationDoesNotRoundOrPropagateLegacyFractionalPieces()
    {
        var record = await Create("External", "DepartmentHandover", 6);
        var lineId = record.State.Lines.Single().Id;
        var legacy = record with { State = record.State with
        {
            Lots = [record.State.Lots.Single() with { Quantity = 6.5m }],
            Movements = record.State.Movements.Select(move => move with { Quantity = 6.5m }).ToArray()
        }, RowVersion = record.RowVersion + 1 };
        Assert.True(await store.SaveAsync(legacy, record.RowVersion, default));
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.BatchAllocateAsync(releaseId,
            new([lineId], "Self", null, null, null, null, Guid.NewGuid(), legacy.RowVersion), "admin", UserRole.Administrator, default));
        var unchanged = await Read();
        Assert.Equal(legacy.RowVersion, unchanged.RowVersion);
        Assert.Equal(6.5m, unchanged.State.Lots.Single().Quantity);
        var corrected = await Service.UpdateAllocationAsync(releaseId,
            new(lotId, "Self", 6, null, null, null, "核对批次计件数量", Guid.NewGuid(), unchanged.RowVersion), "admin", UserRole.Administrator, default);
        Assert.Equal(6, corrected.State.Lots.Single().Quantity);
        Assert.Equal(6.5m, corrected.State.Movements.Single(move => move.Kind == "Assigned").Quantity);
    }

    [Fact]
    public async Task FractionalMaterialCanBeSplitChangedAndReduced()
    {
        var record = await Create("External", "DepartmentHandover", 6.5m, "005");
        var lineId = record.State.Lines.Single().Id;
        await Service.UpdateAllocationAsync(releaseId,
            new(lotId, "Self", 5.5m, null, null, null, null, Guid.NewGuid(), record.RowVersion), "admin", UserRole.Administrator, default);
        await Service.CancelUnassignedDemandAsync(releaseId, new(lineId, .25m, "减量", Guid.NewGuid()), "admin", UserRole.Administrator, default);
        var updated = await Service.AssignAsync(releaseId,
            new(lineId, "Self", 4.25m, null, null, null, Guid.NewGuid()), "admin", UserRole.Administrator, default);
        Assert.Equal(9.75m, updated.State.Lots.Sum(lot => lot.Quantity));
        Assert.Equal(0, ProductionTrackingRules.Unassigned(updated.State, updated.State.Lines.Single()));
    }

    [Theory]
    [InlineData("DepartmentHandover")]
    [InlineData("ResourceOperations")]
    public async Task CancellingUnassignedDemandCannotReduceAllocatedWorkAndBatchAllocationUsesReducedDemand(string mode)
    {
        var record = await Create("Self", mode, 6);
        var input = new CancelUnassignedProductionDemand(record.State.Lines[0].Id, 5, "需求减少", Guid.NewGuid());
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.CancelUnassignedDemandAsync(releaseId, input, "admin", UserRole.Administrator, default));
        record = await Service.CancelUnassignedDemandAsync(releaseId, input with { Quantity = 2 }, "admin", UserRole.Administrator, default);
        var partial = ProductionTrackingRules.Summary(record.State);
        Assert.Equal("部分分配", partial.Status);
        Assert.Equal(1, partial.UnplannedLines);
        Assert.Null(partial.ForecastOn);
        var self = ProductionTrackingRules.Summary(ProductionTrackingRules.SelfProduction(record.State)!);
        Assert.Equal(0, self.UnplannedLines);
        Assert.Equal(record.State.Lots.Single().PromisedOn, self.ForecastOn);
        var promised = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(2);
        record = await Service.BatchAllocateAsync(releaseId, new([record.State.Lines[0].Id], "Self", null, null, promised, "补齐减量后需求", Guid.NewGuid(), record.RowVersion), "admin", UserRole.Administrator, default);
        Assert.Equal(8, record.State.Lots.Sum(l => l.Quantity));
        Assert.Equal(8, ProductionTrackingRules.EffectiveDemand(record.State, record.State.Lines[0]));
        var summary = ProductionTrackingRules.Summary(record.State);
        Assert.NotEqual("部分分配", summary.Status);
        Assert.Equal(0, summary.UnplannedLines);
        Assert.Equal(promised, summary.ForecastOn);
        Assert.Equal(10, record.State.Lines.Single().RequiredQuantity);
        await Assert.ThrowsAsync<PdmRuleException>(() => Service.CancelUnassignedDemandAsync(releaseId, input with { RequestId = Guid.NewGuid(), Quantity = 1 }, "admin", UserRole.Administrator, default));
    }

    [Theory]
    [InlineData("DepartmentHandover")]
    [InlineData("ResourceOperations")]
    public async Task SecondReturnRequiresAnotherHandoverAndPreservesBothPromises(string mode)
    {
        var assigned = await Create("External", mode, 1);
        var permissions = await repository.GetRolePermissionsAsync(UserRole.Administrator, default);
        await repository.SetRolePermissionsAsync("Administrator", permissions.Concat(new[] {
            ProductionCenterPermissions.SupplyView, ProductionCenterPermissions.SupplyFollow
        }).Distinct().ToArray(), default);
        var original = assigned.State.Lots.Single().PromisedOn;
        var day = SupplyRules.Day(DateTimeOffset.UtcNow);
        await Move("ExternalDelivered", 1);
        await Move("QualityReceived", 1);
        SupplyEntry[] first = [];
        for (var round = 1; round <= 2; round++)
        {
            var failed = await Move("Rework", 1, round == 1 ? null : "ReworkReceived");
            var cycle = failed.State.Movements.Last().Id;
            var date = new SupplyCommand(Guid.NewGuid(), lotId, failed.RowVersion, "ReworkPromise", $"第{round}轮交期", Date: day.AddDays(round));
            await Service.SaveSupplyAsync(releaseId, [date], "admin", UserRole.Administrator, default);
            var reminder = new SupplyCommand(Guid.NewGuid(), lotId, (await Read()).RowVersion, "ReworkContact", $"第{round}轮催办", "其他", day.AddDays(round));
            await Service.SaveSupplyAsync(releaseId, [reminder], "admin", UserRole.Administrator, default);
            var sent = await Move("ReworkDelivered", 1);
            var lot = sent.State.Lots.Single();
            Assert.Equal(original, lot.PromisedOn);
            var logs = lot.Supply!.Entries;
            Assert.Equal(2 * round, logs.Length);
            Assert.All(logs[^2..], item => Assert.Equal(cycle, item.ReworkId));
            Assert.Equal(date.Date, logs[^2].After);
            Assert.Equal(reminder.Text, logs[^1].Text);
            if (round == 1) first = logs;
            else Assert.Equal(first, logs[..2]);
            Assert.Equal("返工待收货", ProductionFlowRules.Stage(sent.State, lot));
            await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1, "ReworkReceived"));
            await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkDelivered", 1));
            var received = await Move("ReworkReceived", 1);
            Assert.Equal("待复检", ProductionFlowRules.Stage(received.State, received.State.Lots.Single()));
            await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkReceived", 1));
        }
        var finished = (await Move("Pass", 1, "ReworkReceived")).State;
        Assert.Equal("质检完成／合格待领", ProductionFlowRules.Stage(finished, finished.Lots.Single()));
        Assert.Equal(1, ProductionQuantityFlow.Qualified(finished, finished.Lots.Single()));
        Assert.Single(finished.Movements, m => m.Kind == "ExternalDelivered");
        Assert.Single(finished.Movements, m => m.Kind == "QualityReceived");
        Assert.DoesNotContain(finished.Movements, m => m.Kind == "Issue");
        Assert.Equal(2, finished.Movements.Count(m => m.Kind == "ReworkPromiseChanged"));
    }

    [Fact]
    public async Task ConcessionAndSupplierReturnUseTheSameQuantityPoolsWithSeparateAudit()
    {
        await Create("External", "DepartmentHandover", 4);
        await Move("ExternalDelivered", 4);
        await Move("QualityReceived", 4);
        var initialPermissions = await repository.GetRolePermissionsAsync(UserRole.Administrator, default);
        await repository.SetRolePermissionsAsync("Administrator",
            initialPermissions.Where(code => code != ProductionCenterPermissions.SupplyConcession
                && code != ProductionCenterPermissions.SupplyReturn).ToArray(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Move("ConcessionAccepted", 1));
        await repository.SetRolePermissionsAsync("Administrator", initialPermissions.Concat(new[]
        {
            ProductionCenterPermissions.SupplyConcession, ProductionCenterPermissions.SupplyReturn
        }).Distinct().ToArray(), default);
        await Move("Pass", 1);
        var request = Guid.NewGuid();
        var accepted = await Move("ConcessionAccepted", 1, request: request);
        var replay = await Move("ConcessionAccepted", 1, request: request);
        Assert.Equal(accepted.RowVersion, replay.RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("Pass", 1, request: request));
        var returned = await Move("SupplierReturned", 2);
        Assert.Equal(2, ProductionQuantityFlow.Remaining(returned.State, returned.State.Lots[0], "ReworkDelivered"));
        Assert.Equal(2, ProductionQuantityFlow.Qualified(returned.State, returned.State.Lots[0]));
        Assert.Equal(1, returned.State.Movements.Where(m => m.Disposition == "ConcessionAccepted").Sum(m => m.Quantity));
        Assert.Equal(2, ProductionQuantityFlow.Remaining(returned.State, returned.State.Lots[0], "Issue"));
        await Move("ReworkDelivered", 1);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1, "ReworkReceived"));
        await Move("ReworkReceived", 1);
        await Move("Pass", 1, "ReworkReceived");
        await Move("ReworkDelivered", 1);
        await Move("ReworkReceived", 1);
        var closed = (await Move("Pass", 1, "ReworkReceived")).State;
        Assert.Equal(4, ProductionQuantityFlow.Qualified(closed, closed.Lots[0]));
        Assert.Equal(1, closed.Movements.Where(m => m.Disposition == "ConcessionAccepted").Sum(m => m.Quantity));
        Assert.Single(closed.Movements, move => move.Disposition == "SupplierReturned" && move.Kind == "Rework");
        Assert.Single(closed.Movements, move => move.Disposition == "ConcessionAccepted" && move.Kind == "Pass");
        Assert.Single(closed.Movements, move => move.Kind == "ExternalDelivered");
        Assert.Single(closed.Movements, move => move.Kind == "QualityReceived");
        Assert.DoesNotContain(closed.Movements, move => move.Kind is "Issue" or "Scrap");
    }

    [Theory]
    [InlineData("DepartmentHandover")]
    [InlineData("ResourceOperations")]
    public async Task ExternalReturnsRequireReceiptAndNeverConsumeFirstInspection(string mode)
    {
        await Create("External", mode);
        await Move("ExternalDelivered", 6);
        await Move("QualityReceived", 5);
        await Move("Rework", 3);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkReceived", 1));
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkDelivered", 4));
        var request = Guid.NewGuid();
        await Move("ReworkDelivered", 2, request: request);
        var sent = await Move("ReworkDelivered", 2, request: request);
        Assert.Single(sent.State.Movements, m => m.Kind == "ReworkDelivered");
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1, "ReworkReceived"));
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkReceived", 3));
        await Move("ReworkReceived", 1);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 3));
        await Move("Pass", 2);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1));
        await Move("Pass", 1, "ReworkReceived");
        await Move("StageScrap", 1, "ReworkDelivered");
        await Move("ReworkDelivered", 1);
        await Move("ReworkReceived", 1);
        await Move("Pause", 1, "ReworkReceived");
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1, "ReworkReceived"));
        await Move("Resume", 1, "ReworkReceived");
        var final = (await Move("Pass", 1, "ReworkReceived")).State;
        Assert.Equal(4, ProductionQuantityFlow.Qualified(final, final.Lots.Single()));
        Assert.Equal(6, ProductionTrackingRules.Total(final, lotId, "ExternalDelivered"));
        Assert.Equal(5, ProductionTrackingRules.Total(final, lotId, "QualityReceived"));
    }

    [Fact]
    public async Task RepeatedReworkPartialDeliveriesAndQualityScrapDoNotDuplicateQualifiedQuantity()
    {
        await Create("External", "DepartmentHandover");
        await Move("ExternalDelivered", 6);
        await Move("QualityReceived", 6);
        await Move("Pass", 2);
        await Move("Rework", 4);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("ReworkCompleted", 4));
        await Move("ReworkDelivered", 4);
        await Assert.ThrowsAsync<PdmRuleException>(() => Move("Pass", 1, "ReworkReceived"));
        await Move("ReworkReceived", 4);
        await Move("Rework", 3, "ReworkReceived");
        await Move("Scrap", 1, "ReworkReceived");
        await Move("StageScrap", 1, "Rework");
        await Move("ReworkDelivered", 2);
        await Move("ReworkReceived", 2);
        await Move("Pass", 2, "ReworkReceived");
        await Move("Issue", 4);
        await Move("ExternalDelivered", 4);
        await FinishAvailable();
        var record = await Read();
        Assert.Equal(8, ProductionTrackingRules.Issued(record.State, record.State.Lines[0].Id));
        Assert.Equal(2, ProductionTrackingRules.Unassigned(record.State, record.State.Lines[0]));
    }

    [Fact]
    public async Task ReplayedAndConcurrentExceptionsCannotRetireTheSameQuantityTwice()
    {
        await Create("External", "DepartmentHandover");
        var request = Guid.NewGuid();
        var record = await Move("TaskCancelled", 2, "Assigned", request);
        Assert.Equal(record.RowVersion, (await Move("TaskCancelled", 2, "Assigned", request)).RowVersion);
        await Assert.ThrowsAsync<PdmConflictException>(() => Move("TaskCancelled", 2, "Pass", request));
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            try { await Move("StageScrap", 5, "Assigned"); return true; }
            catch (Exception error) when (error is PdmRuleException or PdmConflictException) { return false; }
        }));
        Assert.Single(outcomes, success => success);
        CheckConservation((await Read()).State);
    }

    [Fact]
    public async Task DifferentResourceGroupProgressKeepsPartialPauseAndScrapConserved()
    {
        var record = await Create("Self", "ResourceOperations");
        var second = new ProductionWorkstation(Guid.NewGuid(), "第二模拟工位", "车床组", true);
        var catalog = await store.ScanCatalogAsync(company, default);
        Assert.True(await store.SaveScanCatalogAsync(catalog with { Workstations = [station, second], Bindings = catalog.Bindings.Select(b =>
            b.Post == "Machining" ? b with { WorkstationIds = [station.Id, second.Id] } : b).ToArray() }, catalog.RowVersion, default));
        record = record with { State = record.State with { Lots = [record.State.Lots[0] with { Schedule = [.. record.State.Lots[0].Schedule,
            new("车床组", DateOnly.FromDateTime(DateTime.UtcNow), 1)] }] } };
        Assert.True(await store.SaveAsync(record, record.RowVersion, default));
        await Move("ProductionReceived", 10);
        await Move("Start", 10);
        await Move("MachiningCompleted", 8);
        await Move("Start", 4, workstationId: second.Id);
        await Move("MachiningCompleted", 2, workstationId: second.Id);
        await Move("Pause", 2, "Start");
        await Move("StageScrap", 2, "Start");
        await FinishAvailable();
        await Move("Resume", 2, "Start");
        await FinishAvailable();
        record = await Read();
        Assert.Equal(8, ProductionTrackingRules.Issued(record.State, record.State.Lines[0].Id));
        Assert.Equal(2, ProductionTrackingRules.Unassigned(record.State, record.State.Lines[0]));
    }
}
