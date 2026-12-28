using System.Diagnostics;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;
using Upton.Pdm.Infrastructure;
using Xunit.Abstractions;

namespace Upton.Pdm.Domain.Tests;

public sealed class ProductionBatchControlTests(ITestOutputHelper output) : IDisposable
{
    private readonly Guid company = Guid.NewGuid();
    private readonly InMemoryPdmRepository repository = new(TimeProvider.System);
    private readonly CountingStore store = new();
    private ProductionTrackingService Service => new(repository, store, TimeProvider.System, new ProductionDrawingService(repository));
    public void Dispose() => TenantContext.Clear();

    private async Task<ProductionTrackingRecord> Create(int count = 2, string route = "Self")
    {
        TenantContext.Set(new(Guid.NewGuid(), company, company, "admin", "Administrator", false, new HashSet<string>()));
        await ProductionTestAuthorization.EnableAsync(repository, company);
        var project = await repository.CreateProjectAsync(new("BATCH-" + Guid.NewGuid().ToString("N"), "批量生产控制模拟", "admin", "vault", "release"), "admin", default);
        var boms = Enumerable.Range(1, count).Select(i => new BomItem(Guid.NewGuid(), project.Id, BomKind.NonStandard,
            i, "BATCH-" + i, "批量模拟件" + i, 10, "件", "钢", "MODEL-" + i, "B", true)).ToArray();
        var release = new ReleasePackage(Guid.NewGuid(), project.Id, "RP-BATCH", ReleasePackageState.Published, null,
            "B", "B", [], DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, "release")
        { Scope = ReleaseScope.NonStandardWithDrawing, NonStandardBomSnapshot = boms, SelectedBomItemIds = boms.Select(item => item.Id).ToArray() };
        await repository.CreateReleasePackageAsync(release, default);
        await store.SaveScanCatalogAsync(new(company, [], []) { FlowMode = "DepartmentHandover" }, 0, default);
        var initial = await Service.ReceiveAsync(release.Id, Guid.NewGuid(), "admin", UserRole.Administrator, default);
        var record = await Service.BatchAllocateAsync(release.Id, new(initial.State.Lines.Select(line => line.Id).ToArray(), route,
            route == "External" ? "模拟供应商" : null, null, DateOnly.FromDateTime(DateTime.UtcNow), "批量模拟分配", Guid.NewGuid(), initial.RowVersion),
            "admin", UserRole.Administrator, default);
        store.Reset();
        return record;
    }

    private static BatchProductionControl Input(ProductionTrackingRecord record, string kind, decimal quantity = 10) =>
        new(kind, record.State.Lots.Select(lot => new ProductionControlItem(lot.Id, "Assigned", quantity)).ToArray(),
            "现场核对完成，实物已隔离", Guid.NewGuid(), record.RowVersion);
    private Task<ProductionTrackingRecord> Batch(ProductionTrackingRecord record, BatchProductionControl input, CancellationToken ct = default) =>
        Service.BatchControlsAsync(record.State.ReleasePackageId, input, "admin", UserRole.Administrator, ct);

    [Theory]
    [InlineData("Pause", "Self")]
    [InlineData("Resume", "Self")]
    [InlineData("TaskCancelled", "Self")]
    [InlineData("Cancelled", "Self")]
    [InlineData("Pause", "External")]
    [InlineData("Resume", "External")]
    [InlineData("TaskCancelled", "External")]
    [InlineData("Cancelled", "External")]
    public async Task FourControlsUseOneSaveAndKeepQuantityAndAuditSemantics(string kind, string route)
    {
        var initial = await Create(route: route);
        if (kind == "Resume") initial = await Batch(initial, Input(initial, "Pause"));
        store.Reset();
        var request = Input(initial, kind);
        var saved = await Batch(initial, request);
        Assert.Equal(initial.RowVersion + 1, saved.RowVersion);
        Assert.Equal(1, store.Saves);
        Assert.Single(saved.State.ControlBatches, batch => batch.RequestId == request.RequestId);
        var movements = saved.State.Movements.Where(movement => movement.RequestId == request.RequestId).ToArray();
        Assert.Equal(2, movements.Length);
        Assert.All(movements, movement =>
        {
            Assert.Equal(kind, movement.Kind);
            Assert.Equal("admin", movement.Actor);
            Assert.Equal("测试管理员", movement.ActorName);
            Assert.Equal("Control", movement.Post);
            Assert.Equal(request.Reason, movement.Note);
            Assert.Equal("Assigned", movement.SourceKind);
            Assert.False(string.IsNullOrWhiteSpace(movement.ToStage));
        });
        Assert.All(saved.State.Lots, lot => Assert.Equal(kind == "Pause", lot.Paused));
        Assert.Equal(kind == "Cancelled" ? 0 : 20, saved.State.Lines.Sum(line => ProductionTrackingRules.EffectiveDemand(saved.State, line)));
        Assert.Equal(kind == "TaskCancelled" ? 20 : 0, saved.State.Lines.Sum(line => ProductionTrackingRules.Unassigned(saved.State, line)));
        Assert.DoesNotContain(saved.State.Movements, movement => movement.Kind is "Pass" or "Issue");
    }

    [Fact]
    public async Task InvalidMemberDuplicateFractionOrStaleVersionCannotPartiallyCommit()
    {
        var initial = await Create();
        var request = Input(initial, "Pause", 2);
        var first = request.Items[0];
        var invalid = request with { Items = [first, request.Items[1] with { Quantity = 11 }] };
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(initial, invalid));
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(initial, request with { Items = [first, first] }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(initial, request with { Items = [first with { Quantity = 0.5m }] }));
        await Assert.ThrowsAsync<PdmNotFoundException>(() => Batch(initial, request with { Items = [first, first with { LotId = Guid.NewGuid() }] }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Batch(initial, request with { ExpectedRowVersion = initial.RowVersion - 1 }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(initial, request with { Reason = " " }));
        Assert.Equal(0, store.Saves);
        var unchanged = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        Assert.Equal(initial.RowVersion, unchanged.RowVersion);
        Assert.Empty(unchanged.State.ControlBatches);
        Assert.DoesNotContain(unchanged.State.Movements, movement => movement.Kind == "Pause");
    }

    [Fact]
    public async Task FullRequestReplayIsOrderIndependentButCannotChangeOrDowngradeToSingleMovement()
    {
        var initial = await Create();
        var request = Input(initial, "Cancelled");
        var saved = await Batch(initial, request);
        var replayed = await Batch(initial, request with { Items = request.Items.Reverse().ToArray() });
        Assert.Equal(saved.RowVersion, replayed.RowVersion);
        Assert.Equal(1, store.Saves);
        await Assert.ThrowsAsync<PdmConflictException>(() => Batch(initial, request with { Items = [request.Items[0]] }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Batch(initial, request with { Reason = "另一原因" }));
        await Assert.ThrowsAsync<PdmConflictException>(() => Service.RecordAsync(initial.State.ReleasePackageId,
            new(request.Items[0].LotId, request.Kind, 10, request.RequestId, request.Reason, SourceKind: "Assigned"), "admin", UserRole.Administrator, default));
        var catalog = await store.ScanCatalogAsync(company, default);
        await store.SaveScanCatalogAsync(catalog with { ControlRoleCodes = ["Administrator"] }, catalog.RowVersion, default);
        var administrator = await repository.GetRolePermissionsAsync(UserRole.Administrator, default);
        await repository.SetRolePermissionsAsync("Administrator",
            administrator.Where(code => code != PermissionCodes.ProductionFlowControl).ToArray(), default);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Batch(initial, request));
        var actions = await Service.BatchControlActionsAsync(initial.State.ReleasePackageId, "admin", UserRole.Administrator, default);
        Assert.False(actions.CanControl);
        Assert.Empty(actions.Actions);
        TenantContext.Set(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "admin", "Administrator", false, new HashSet<string>()));
        await Assert.ThrowsAsync<PdmNotFoundException>(() => Batch(initial, request));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentCasHasNoPartialCommitAndIdenticalRequestReplays(bool sameRequest)
    {
        var initial = await Create();
        var request = Input(initial, "Pause", 3);
        var entered = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        store.BeforeSave = async () => { if (Interlocked.Increment(ref entered) == 2) gate.SetResult(); await gate.Task; };
        async Task<bool> Run(BatchProductionControl input)
        {
            try { await Batch(initial, input); return true; }
            catch (PdmConflictException) { return false; }
        }
        var results = await Task.WhenAll(Run(request), Run(sameRequest ? request : request with { RequestId = Guid.NewGuid() }));
        Assert.Equal(sameRequest ? 2 : 1, results.Count(success => success));
        var saved = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        Assert.Equal(initial.RowVersion + 1, saved.RowVersion);
        Assert.Single(saved.State.ControlBatches);
        Assert.Equal(2, saved.State.Movements.Count(movement => movement.Kind == "Pause"));
        Assert.All(saved.State.Lots, lot => Assert.Equal(3, ProductionQuantityFlow.Paused(saved.State, lot)));
    }

    [Fact]
    public async Task CancellationAndInvalidDrawingLeaveEverySelectedLotUnchanged()
    {
        var initial = await Create();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Batch(initial, Input(initial, "Pause"), cancellation.Token));
        Assert.Equal(0, store.Saves);
        using var duringCommit = new CancellationTokenSource();
        store.BeforeSave = () => { duringCommit.Cancel(); return Task.CompletedTask; };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Batch(initial, Input(initial, "Pause"), duringCommit.Token));
        Assert.Equal(initial.RowVersion, (await store.FindAsync(initial.State.ReleasePackageId, default))!.RowVersion);
        store.Reset();
        var invalid = initial with { State = initial.State with { Lines = initial.State.Lines.Select((line, index) =>
            index == 1 ? line with { SourceDocumentId = Guid.NewGuid() } : line).ToArray() } };
        Assert.True(await store.SaveAsync(invalid, initial.RowVersion, default));
        invalid = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        store.Reset();
        await Assert.ThrowsAsync<PdmConflictException>(() => Batch(invalid, Input(invalid, "Pause")));
        Assert.Equal(0, store.Saves);
        Assert.DoesNotContain((await store.FindAsync(initial.State.ReleasePackageId, default))!.State.Movements, movement => movement.Kind == "Pause");
    }

    [Fact]
    public async Task MultiplePoolsOfFrozenLotKeepPartialHoldsAndClearScheduleOnlyAfterFullCancellation()
    {
        var initial = await Create(1);
        var lot = initial.State.Lots[0];
        var changed = initial with { State = initial.State with
        {
            Lots = [lot with { Frozen = true, Schedule = [new("模拟资源组", DateOnly.FromDateTime(DateTime.UtcNow), 1)], EstimatedHours = 1 }],
            Movements = [.. initial.State.Movements, new(Guid.NewGuid(), Guid.NewGuid(), lot.Id, "ProductionReceived", 4, "admin", DateTimeOffset.UtcNow)]
        } };
        Assert.True(await store.SaveAsync(changed, initial.RowVersion, default));
        initial = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        var holds = new ProductionControlItem[] { new(lot.Id, "Assigned", 2), new(lot.Id, "ProductionReceived", 1) };
        var paused = await Batch(initial, new("Pause", holds, "分别隔离两个环节", Guid.NewGuid(), initial.RowVersion));
        Assert.Equal(3, ProductionQuantityFlow.Paused(paused.State, paused.State.Lots[0]));
        Assert.Single(paused.State.Lots[0].Schedule);
        var resumed = await Batch(paused, new("Resume", holds, "现场已确认恢复", Guid.NewGuid(), paused.RowVersion));
        Assert.True(resumed.State.Lots[0].Frozen);
        Assert.Equal(0, ProductionQuantityFlow.Paused(resumed.State, resumed.State.Lots[0]));
        var cancelled = await Batch(resumed, new("TaskCancelled", [new(lot.Id, "Assigned", 6), new(lot.Id, "ProductionReceived", 4)],
            "旧版实物全部退回并另行分配", Guid.NewGuid(), resumed.RowVersion));
        Assert.Equal(10, ProductionTrackingRules.Unassigned(cancelled.State, cancelled.State.Lines[0]));
        Assert.Equal(0, ProductionQuantityFlow.Outstanding(cancelled.State, cancelled.State.Lots[0]));
        Assert.Empty(cancelled.State.Lots[0].Schedule);
        Assert.Equal(0, cancelled.State.Lots[0].EstimatedHours);
        Assert.DoesNotContain(cancelled.State.Movements, movement => movement.Kind is "Pass" or "Issue");
    }

    [Fact]
    public async Task HeldPoolsCanBeCancelledDirectlyAcrossMixedStagesAndLegacyLots()
    {
        var initial = await Create(2);
        var first = initial.State.Lots[0];
        var legacy = initial.State.Lots[1];
        var changed = initial.State with
        {
            Lots = [first, legacy with { Paused = true }],
            Movements = [.. initial.State.Movements, new(Guid.NewGuid(), Guid.NewGuid(), first.Id, "ProductionReceived", 4, "admin", DateTimeOffset.UtcNow)]
        };
        Assert.True(await store.SaveAsync(initial with { State = changed }, initial.RowVersion, default));
        initial = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        ProductionControlItem[] holds = [new(first.Id, "Assigned", 6), new(first.Id, "ProductionReceived", 4)];
        var paused = await Batch(initial, new("Pause", holds, "待核对", Guid.NewGuid(), initial.RowVersion));
        var options = await Service.BatchControlActionsAsync(paused.State.ReleasePackageId, "admin", UserRole.Administrator, default);
        var cancel = options.Actions.Where(a => a.Kind == "Cancelled").ToArray();
        Assert.Equal(3, cancel.Length);
        Assert.All(cancel, option => Assert.Equal(option.RemainingQuantity, option.PausedQuantity));
        var request = new BatchProductionControl("Cancelled", [.. holds, new(legacy.Id, "Assigned", 10)],
            "订单撤回，已签收实物已退库", Guid.NewGuid(), paused.RowVersion);
        store.Reset();
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(paused, request with { Reason = " " }));
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(paused, request with
            { Items = [.. holds, new(legacy.Id, "Assigned", 11)] }));
        Assert.Equal(0, store.Saves);
        var saved = await Batch(paused, request);
        Assert.Equal(saved.RowVersion, (await Batch(paused, request)).RowVersion);
        Assert.Equal(1, store.Saves);
        Assert.Equal(20, saved.State.Movements.Sum(m => m.CancelledPauseQuantity));
        Assert.All(saved.State.Lots, lot => Assert.False(lot.Paused));
        Assert.DoesNotContain(saved.State.Movements, m => m.Kind == "Resume");
        Assert.Equal(4, ProductionTrackingRules.Total(saved.State, first.Id, "ProductionReceived"));
        Assert.All(saved.State.Lines, line => Assert.Equal(0, ProductionTrackingRules.EffectiveDemand(saved.State, line)));
    }

    [Fact]
    public async Task LegacyWholeLotPauseRequiresFullResumeWithExplicitNullSource()
    {
        var initial = await Create(1);
        Assert.True(await store.SaveAsync(initial with { State = initial.State with { Lots = [initial.State.Lots[0] with { Paused = true }] } }, initial.RowVersion, default));
        initial = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        var request = new BatchProductionControl("Resume", [new(initial.State.Lots[0].Id, null, 1)], "恢复历史整批暂停", Guid.NewGuid(), initial.RowVersion);
        await Assert.ThrowsAsync<PdmRuleException>(() => Batch(initial, request));
        var saved = await Batch(initial, request with { Items = [request.Items[0] with { Quantity = 10 }] });
        Assert.False(saved.State.Lots[0].Paused);
    }

    [Fact]
    public async Task HundredSelectionsReplaceRepeatedRequestsAndStoreWritesWithOneCommit()
    {
        const int count = 100;
        var initial = await Create(count);
        var batchInput = Input(initial, "Pause", 2);
        await Service.BatchControlActionsAsync(initial.State.ReleasePackageId, "admin", UserRole.Administrator, default);
        store.Reset();
        const int preflightSamples = 10;
        var preflight = Stopwatch.StartNew();
        for (var i = 0; i < preflightSamples; i++)
        {
            var context = await Service.BatchControlActionsAsync(initial.State.ReleasePackageId, "admin", UserRole.Administrator, default);
            if (context.Actions.Count(action => action.Kind == "Pause") != count)
                throw new InvalidOperationException("应返回每个生产批次的暂停动作。");
        }
        preflight.Stop();
        output.WriteLine($"同一进程/内存仓储，{count}批次，预热1次后测量{preflightSamples}次候选检查：均值{preflight.Elapsed.TotalMilliseconds / preflightSamples:F1}ms；状态读取{store.Reads / preflightSamples}次/请求、扫码配置读取{store.CatalogReads / preflightSamples}次/请求、保存{store.Saves}次。");
        store.Reset();
        var timer = Stopwatch.StartNew();
        var batch = await Batch(initial, batchInput);
        var batchElapsed = timer.Elapsed.TotalMilliseconds;
        var batchReads = store.Reads;
        var batchCatalogReads = store.CatalogReads;
        Assert.Equal(1, store.Saves);
        Assert.True(await store.SaveAsync(batch with { State = initial.State }, batch.RowVersion, default));
        store.Reset();
        timer.Restart();
        foreach (var item in batchInput.Items)
            await Service.RecordAsync(initial.State.ReleasePackageId,
                new(item.LotId, "Pause", item.Quantity, Guid.NewGuid(), batchInput.Reason, SourceKind: item.SourceKind), "admin", UserRole.Administrator, default);
        timer.Stop();
        Assert.Equal(count, store.Saves);
        var single = (await store.FindAsync(initial.State.ReleasePackageId, default))!;
        Assert.Equal(batch.State.Movements.Count, single.State.Movements.Count);
        output.WriteLine($"同一进程/内存仓储/热运行，{count}条物料、{count}批次，每批10件选2件，无文件网络：逐项{timer.Elapsed.TotalMilliseconds:F1}ms，批量{batchElapsed:F1}ms；状态读取{store.Reads - 1}→{batchReads}，扫码配置读取{store.CatalogReads}→{batchCatalogReads}，状态CAS保存{count}→1。包含权限、准备、逐项规则、提交；不代表现场MySQL/网络耗时。");
    }

    private sealed class CountingStore : IProductionTrackingStore
    {
        private readonly InMemoryProductionTrackingStore inner = new(DateTimeOffset.UtcNow.AddMinutes(-1));
        public int Saves;
        public int Reads;
        public int CatalogReads;
        public Func<Task>? BeforeSave;
        public void Reset() { Saves = Reads = CatalogReads = 0; BeforeSave = null; }
        public async Task<bool> SaveAsync(ProductionTrackingRecord record, long expectedVersion, CancellationToken ct)
        { Interlocked.Increment(ref Saves); if (BeforeSave is not null) await BeforeSave(); ct.ThrowIfCancellationRequested(); return await inner.SaveAsync(record, expectedVersion, ct); }
        public Task<ProductionTrackingRecord?> FindAsync(Guid id, CancellationToken ct) { Reads++; return inner.FindAsync(id, ct); }
        public Task<ProductionScanCatalog> ScanCatalogAsync(Guid id, CancellationToken ct) { CatalogReads++; return inner.ScanCatalogAsync(id, ct); }
        public Task<bool> SaveScanCatalogAsync(ProductionScanCatalog value, long version, CancellationToken ct) => inner.SaveScanCatalogAsync(value, version, ct);
        public Task<DateTimeOffset> ActivationAtAsync(CancellationToken ct) => inner.ActivationAtAsync(ct);
        public Task<IReadOnlyList<ProductionTrackingSettingChange>> TrackingHistoryAsync(Guid id, CancellationToken ct) => inner.TrackingHistoryAsync(id, ct);
        public Task<bool> AppendTrackingSettingAsync(Guid id, ProductionTrackingSettingChange change, CancellationToken ct) => inner.AppendTrackingSettingAsync(id, change, ct);
        public Task<IReadOnlyList<ProductionTrackingRecord>> ListProjectAsync(Guid id, CancellationToken ct) => inner.ListProjectAsync(id, ct);
        public Task<IReadOnlyList<ProductionTrackingRecord>> ListCompanyAsync(Guid id, CancellationToken ct) => inner.ListCompanyAsync(id, ct);
        public Task<IReadOnlyList<ProductionTrackingRecord>> FindNameplateSerialAsync(string serial, Guid? id, CancellationToken ct) => inner.FindNameplateSerialAsync(serial, id, ct);
        public Task<ProductionTrackingRecord> CreateAsync(ProductionTrackingState state, CancellationToken ct) => inner.CreateAsync(state, ct);
        public Task<ProductionCapacityState> CapacityAsync(Guid id, CancellationToken ct) => inner.CapacityAsync(id, ct);
        public Task<bool> SaveCapacityAsync(ProductionCapacityState value, long version, CancellationToken ct) => inner.SaveCapacityAsync(value, version, ct);
        public Task<bool> SaveScheduleAsync(ProductionTrackingRecord value, long version, CancellationToken ct) => inner.SaveScheduleAsync(value, version, ct);
        public Task<bool> SaveTransferAsync(ProductionTrackingRecord old, long oldVersion, ProductionTrackingRecord current, long currentVersion, CancellationToken ct) => inner.SaveTransferAsync(old, oldVersion, current, currentVersion, ct);
    }
}
