using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProductionLine(
    Guid Id, string MaterialKey, IReadOnlyList<Guid> SourceBomItemIds, string DrawingNumber,
    string Name, string Revision, string Unit, decimal RequiredQuantity, string Priority,
    DateOnly? RequiredOn, string? Material, string? SurfaceTreatment, string? HeatTreatment,
    Guid? SourceDocumentId)
{
    public NameplateContent? NameplateContent { get; init; }
    public string? DisplayRevision { get; init; }
    public string MaterialCode { get; init; } = string.Empty;
    public IReadOnlyList<Guid> SourceTrackingIds { get; init; } = [];
    public Guid? SourceVersionId { get; init; }
    public decimal? ReleaseDemandLimit { get; init; }
    public Guid? SupersededByPackageId { get; init; }
    public Guid? ReductionPackageId { get; init; }
    public decimal? SourceUnassignedQuantity { get; init; }
}

public sealed record ProductionLot(
    Guid Id, Guid LineId, string Route, decimal Quantity, string? Supplier, string? Assignee,
    DateOnly? PromisedOn, string? ResourceGroupId, DateOnly? PlannedOn, decimal EstimatedHours,
    bool Paused = false, bool Frozen = false, string? FreezeReason = null,
    Guid? FrozenByReleasePackageId = null)
{
    public IReadOnlyList<ProductionScheduleSlot> Schedule { get; init; } = [];
    public Guid? SupplierId { get; init; }
    // 仅跟单接口可读，制造查询、扫码和采购跟踪不返回催办或异常详情。
    [System.Text.Json.Serialization.JsonIgnore] public SupplyLog? Supply { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public SupplyArchive[] SupplyArchives { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public SupplyDetailData? SupplyDetail { get; init; }
    public Guid? AllocationBaselineId { get; init; }
}

public sealed record ProductionScheduleSlot(string ResourceGroupId, DateOnly Date, decimal Hours);

public sealed record ProductionMovement(
    Guid Id, Guid RequestId, Guid LotId, string Kind, decimal Quantity, string Actor,
    DateTimeOffset OccurredAt, string? Note = null, string? Recipient = null)
{
    public ProductionLabelSnapshot? Label { get; init; }
    public string? ActorName { get; init; }
    public string? ActorRoles { get; init; }
    public Guid? BindingId { get; init; }
    public string? Post { get; init; }
    public Guid? WorkstationId { get; init; }
    public string? WorkstationName { get; init; }
    public string? ResourceGroup { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Disposition { get; init; }
    public string? FromStage { get; init; }
    public string? ToStage { get; init; }
    public bool ResetsFlow { get; init; }
    public string? OperationName { get; init; }
    public string? SourceKind { get; init; }
    public decimal CancelledPauseQuantity { get; init; }
    public IReadOnlyList<ProductionFlowCredit> FlowCredits { get; init; } = [];
}

public sealed record ProductionTrackingState(
    Guid ReleasePackageId, Guid ProjectId, Guid CompanyId, string ProjectCode, string ProjectName,
    string PackageNumber, ReleaseScope Scope, DateTimeOffset PublishedAt,
    IReadOnlyList<ProductionLine> Lines, IReadOnlyList<ProductionLot> Lots,
    IReadOnlyList<ProductionMovement> Movements, string? ReceivedBy = null,
    DateTimeOffset? ReceivedAt = null)
{
    public IReadOnlyList<ProductionPrintJob> PrintJobs { get; init; } = [];
    public string FlowMode { get; init; } = "ResourceOperations";
    public IReadOnlyList<ProductionFlowNode>? FlowNodes { get; init; }
    public Guid? FormalReleasePackageId { get; init; }
    public IReadOnlyList<ProductionLineAdjustment> DeliveryAdjustments { get; init; } = [];
    public IReadOnlyList<ProductionRevisionDecision> RevisionDecisions { get; init; } = [];
    public IReadOnlyList<ProductionDemandCancellation> DemandCancellations { get; init; } = [];
    public IReadOnlyList<ProductionControlBatch> ControlBatches { get; init; } = [];
    public string FlowStatus { get; init; } = "Active";
    public IReadOnlyList<ProductionPackageEvent> PackageEvents { get; init; } = [];
}

public sealed record ProductionControlItem(Guid LotId, string? SourceKind, decimal Quantity);
public sealed record BatchProductionControl(string Kind, IReadOnlyList<ProductionControlItem> Items,
    string Reason, Guid RequestId, long? ExpectedRowVersion = null);
public sealed record ProductionControlBatch(Guid RequestId, string Kind, IReadOnlyList<ProductionControlItem> Items,
    string Reason, string Actor, DateTimeOffset OccurredAt);

public sealed record ProductionDemandCancellation(Guid RequestId, Guid LineId, decimal Quantity, string Reason, string Actor, DateTimeOffset OccurredAt)
{
    public Guid? ReductionPackageId { get; init; }
}
public sealed record CancelUnassignedProductionDemand(Guid LineId, decimal Quantity, string Reason, Guid RequestId);

public sealed record ProductionLineAdjustment(Guid Id, Guid RequestId, Guid LineId,
    string Priority, DateOnly? RequiredOn, string Reason, string Actor, DateTimeOffset UpdatedAt);
public sealed record ProductionRevisionDecision(Guid RequestId, Guid OldLotId,
    Guid ChangedReleasePackageId, string Action, decimal Quantity, string Reason,
    string Actor, DateTimeOffset DecidedAt);

public sealed record ProductionTrackingRecord(ProductionTrackingState State, long RowVersion);

public sealed record ProductionCapacityDay(string ResourceGroupId, DateOnly Date, decimal AvailableHours);
public sealed record ProductionCapacityState(Guid CompanyId, IReadOnlyList<ProductionCapacityDay> Days,
    long RowVersion = 0);
public sealed record ProductionScheduleInput(Guid LotId, IReadOnlyList<ProductionScheduleSlot> Slots,
    DateOnly PromisedOn, Guid RequestId, string? ChangeReason = null);
public sealed record ProductionCapacityInput(string ResourceGroupId, DateOnly Date,
    decimal AvailableHours, long ExpectedRowVersion);
public sealed record ProductionCapacityUsage(string ResourceGroupId, DateOnly Date, decimal AvailableHours,
    decimal CommittedHours);
public sealed record ProductionScanResult(Guid ReleasePackageId, Guid LineId, Guid? LotId,
    string PackageNumber, string DrawingNumber, string Name, string Revision,
    string Status)
{
    public decimal? RequiredQuantity { get; init; }
    public decimal? UnassignedQuantity { get; init; }
    public decimal? LotQuantity { get; init; }
    public string? Unit { get; init; }
    public bool IsSupplement { get; init; }
    public Guid? RelatedToLineId { get; init; }
}
public sealed record UpdateProductionLineDelivery(Guid LineId, string Priority,
    DateOnly? RequiredOn, string Reason, Guid RequestId);
public sealed record UpdateProductionLotPromise(Guid LotId, DateOnly PromisedOn,
    string Reason, Guid RequestId);
public sealed record ResolveProductionRevision(Guid LotId, Guid ChangedReleasePackageId,
    string Action, string Reason, Guid RequestId, decimal? Quantity = null);
public sealed record ProductionOpeningLot(string MaterialKey, string Route, decimal Quantity,
    string Stage, string? Supplier = null, string? Assignee = null,
    DateOnly? PromisedOn = null, string? Recipient = null);
public sealed record IncludeExistingProductionRelease(DateTimeOffset VerifiedAt, bool Received,
    IReadOnlyList<string> VerifiedMaterialKeys, IReadOnlyList<ProductionOpeningLot> Lots,
    string VerificationNote);

public sealed record ManufacturingRevision(Guid ReleaseId, long Version)
{
    public static string Stamp(IEnumerable<ManufacturingRevision> items, DateOnly day)
    {
        var text = day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture) + "|" +
            string.Join('|', items.OrderBy(x => x.ReleaseId).Select(x => $"{x.ReleaseId:N}/{x.Version}"));
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));
    }
}

public partial interface IProductionTrackingStore
{
    async Task<string> ManufacturingStampAsync(Guid projectId, Guid companyId, DateOnly day, CancellationToken ct) =>
        ManufacturingRevision.Stamp((await ListProjectAsync(projectId, ct)).Where(r => r.State.CompanyId == companyId)
            .Select(r => new ManufacturingRevision(r.State.ReleasePackageId, r.RowVersion)), day);
    Task<ProductionScanCatalog> ScanCatalogAsync(Guid companyId, CancellationToken ct);
    Task<bool> SaveScanCatalogAsync(ProductionScanCatalog catalog, long expectedVersion, CancellationToken ct);
    Task<DateTimeOffset> ActivationAtAsync(CancellationToken ct);
    Task<IReadOnlyList<ProductionTrackingRecord>> ListProjectAsync(Guid projectId, CancellationToken ct);
    async Task<IReadOnlyList<ProductionTrackingRecord>> ListSelfAsync(Guid companyId, Guid[] projects, CancellationToken ct)
    {
        var ids = projects.ToHashSet();
        return (await ListCompanyAsync(companyId, ct)).Where(r => ids.Contains(r.State.ProjectId)
            && SupplyRules.NonStandard(r.State.Scope) && r.State.Lots.Any(l => l.Route == "Self")).ToArray();
    }
    async Task<IReadOnlyList<ProductionTrackingRecord>> ListSupplyAsync(Guid companyId, Guid[] projects, CancellationToken ct)
    {
        var ids = projects.ToHashSet();
        return (await ListCompanyAsync(companyId, ct)).Where(r => ids.Contains(r.State.ProjectId)
            && SupplyRules.NonStandard(r.State.Scope) && r.State.Lots.Any(l => l.Route == "External")).ToArray();
    }
    Task<IReadOnlyList<ProductionTrackingRecord>> ListCompanyAsync(Guid companyId, CancellationToken ct);
    Task<IReadOnlyList<ProductionTrackingRecord>> FindNameplateSerialAsync(string serialNumber, Guid? companyId, CancellationToken ct);
    Task<ProductionTrackingRecord?> FindAsync(Guid releasePackageId, CancellationToken ct);
    Task<ProductionTrackingRecord> CreateAsync(ProductionTrackingState state, CancellationToken ct);
    Task<bool> SaveAsync(ProductionTrackingRecord record, long expectedVersion, CancellationToken ct);
    Task<ProductionCapacityState> CapacityAsync(Guid companyId, CancellationToken ct);
    Task<bool> SaveCapacityAsync(ProductionCapacityState value, long expectedVersion, CancellationToken ct);
    Task<bool> SaveScheduleAsync(ProductionTrackingRecord record, long expectedVersion, CancellationToken ct);
    Task<bool> SaveTransferAsync(ProductionTrackingRecord previous, long previousVersion,
        ProductionTrackingRecord current, long currentVersion, CancellationToken ct);
}

public interface IProductionTrackingObserver
{
    Task PublishedAsync(Guid releasePackageId, CancellationToken ct);
}

public sealed record ProductionTrackingProject(Guid Id, string Code, string Name,
    IReadOnlyList<ProductionTrackingSummary> Packages);

public sealed record ProductionTrackingSummary(Guid ReleasePackageId, Guid ProjectId, string ProjectCode,
    string ProjectName, string PackageNumber, ReleaseScope Scope, DateTimeOffset PublishedAt,
    string Status, int TotalLines, int QualifiedLines, int IssuedLines, int UrgentLines,
    int PriorityLines, DateOnly? FirstRequiredOn, DateOnly? ForecastOn,
    int AtRiskLines, int UnplannedLines, decimal TotalQuantity = 0)
{
    public DateTimeOffset? ReceivedAt { get; init; }
    public bool HasReleaseAttention { get; init; }
    public bool HasUnscheduledProduction { get; init; }
    public int? DrawingDocumentCount { get; init; }
    public string FlowStatus { get; init; } = "Active";
    public IReadOnlyList<string> AllowedPackageActions { get; init; } = [];
}

public sealed record AssignProductionLot(Guid LineId, string Route, decimal Quantity, string? Supplier,
    string? Assignee, DateOnly? PromisedOn, Guid RequestId, Guid? SupplierId = null);
public sealed record UpdateProductionLotAllocation(Guid LotId, string Route, decimal Quantity,
    string? Supplier, string? Assignee, DateOnly? PromisedOn, string? Reason,
    Guid RequestId, long ExpectedRowVersion, Guid? SupplierId = null);
public sealed record BatchProductionAllocation(IReadOnlyList<Guid> LineIds, string Route,
    string? Supplier, string? Assignee, DateOnly? PromisedOn, string? Reason,
    Guid RequestId, long ExpectedRowVersion, Guid? SupplierId = null);

public sealed record RecordProductionMovement(Guid LotId, string Kind, decimal Quantity,
    Guid RequestId, string? Note = null, string? Recipient = null, Guid? WorkstationId = null, string? SourceKind = null,
    Guid? LabelPrinterId = null);

public sealed class ProductionMovementInactiveException(ProductionTrackingState state)
    : PdmRuleException(ProductionTrackingRules.InactiveHint(state))
{
    public string FlowStatus { get; } = state.FlowStatus;
}

public static partial class ProductionTrackingRules
{
    public static ProductionTrackingState? SelfProduction(ProductionTrackingState state) => ForRoute(state, "Self");
    public static ProductionTrackingState? ExternalProduction(ProductionTrackingState state) => ForRoute(state, "External");
    private static ProductionTrackingState? ForRoute(ProductionTrackingState state, string route)
    {
        var lots = state.Lots.Where(lot => lot.Route == route).ToArray();
        if (lots.Length == 0) return null;
        var quantities = lots.GroupBy(lot => lot.LineId).ToDictionary(group => group.Key,
            group => group.Sum(lot => lot.Quantity - Total(state, lot.Id, "Scrap") - Total(state, lot.Id, "TaskCancelled")));
        var lotIds = lots.Select(lot => lot.Id).ToHashSet();
        return state with
        {
            Lines = state.Lines.Where(line => quantities.ContainsKey(line.Id))
                .Select(line => line with { RequiredQuantity = quantities[line.Id], SourceUnassignedQuantity = Unassigned(state, line) }).ToArray(),
            Lots = lots, Movements = state.Movements.Where(item => lotIds.Contains(item.LotId)).ToArray()
        };
    }

    public static string? AllocationChangeBlockReason(ProductionTrackingState state, ProductionLot lot)
    {
        if (lot.Frozen || lot.Paused) return "该批次已冻结或暂停，请先处理后再修改分配。";
        return state.Movements.Any(item => item.LotId == lot.Id
            && item.Kind is not ("Assigned" or "Scheduled" or "PromiseChanged" or "AllocationChanged" or "ProductionReceived"))
            ? "该批次已有加工、交付、取消或转版记录，不能修改分配。" : null;
    }

    public static decimal Total(ProductionTrackingState state, Guid lotId, string kind) =>
        ProductionFlowRules.ActiveMovements(state, lotId).Where(item => item.Kind == kind || kind == "Scrap" && item.Kind == "StageScrap").Sum(item => item.Quantity);

    public static decimal Qualified(ProductionTrackingState state, Guid lineId) =>
        state.Lots.Where(lot => lot.LineId == lineId).Sum(lot => ProductionQuantityFlow.Qualified(state, lot));

    public static decimal Unassigned(ProductionTrackingState state, ProductionLine line) => line.SourceUnassignedQuantity ?? Math.Max(0,
        EffectiveDemand(state, line) - Assigned(state, line.Id));

    public static decimal Assigned(ProductionTrackingState state, Guid lineId) =>
        state.FlowStatus == "Cancelled" ? Issued(state, lineId) :
        state.Lots.Where(lot => lot.LineId == lineId).Sum(lot => Math.Max(0, lot.Quantity
            - Total(state, lot.Id, "Scrap") - Total(state, lot.Id, "TaskCancelled")
            - Total(state, lot.Id, "Cancelled") - Total(state, lot.Id, "Transferred")));

    public static decimal OutstandingForChange(ProductionTrackingState state, ProductionLot lot) =>
        state.FlowStatus == "Cancelled" ? 0 :
        Math.Max(0, lot.Quantity - Total(state, lot.Id, "Issue") - Total(state, lot.Id, "Scrap")
            - Total(state, lot.Id, "Cancelled") - Total(state, lot.Id, "TaskCancelled") - Total(state, lot.Id, "Transferred"));

    public static decimal Issued(ProductionTrackingState state, Guid lineId) =>
        state.Lots.Where(lot => lot.LineId == lineId).Sum(lot => Total(state, lot.Id, "Issue"));

    // 自制、外协投影的需求仅包含该路线已分配的批次。来源剩余量只用于提示整包待分配需求。
    private static bool NeedsAllocation(ProductionTrackingState state, ProductionLine line) =>
        !line.SourceUnassignedQuantity.HasValue && Unassigned(state, line) > 0;

    public static decimal EffectiveDemand(ProductionTrackingState state, ProductionLine line) =>
        state.FlowStatus == "Cancelled" ? Issued(state, line.Id) :
        Math.Max(0, Math.Min(line.ReleaseDemandLimit.HasValue && !line.SourceUnassignedQuantity.HasValue
            ? line.ReleaseDemandLimit.Value - state.DemandCancellations.Where(item => item.LineId == line.Id &&
                item.ReductionPackageId == line.ReductionPackageId).Sum(item => item.Quantity)
            : line.RequiredQuantity, line.RequiredQuantity - state.Lots.Where(lot => lot.LineId == line.Id)
            .Sum(lot => Total(state, lot.Id, "Cancelled") + Total(state, lot.Id, "Transferred"))
            - (line.SourceUnassignedQuantity.HasValue ? 0 : state.DemandCancellations.Where(item => item.LineId == line.Id).Sum(item => item.Quantity))));

    public static int QualifiedLines(ProductionTrackingState state) =>
        state.Lines.Count(line => EffectiveDemand(state, line) > 0
            && Qualified(state, line.Id) >= EffectiveDemand(state, line));

    public static int IssuedLines(ProductionTrackingState state) =>
        state.Lines.Count(line => EffectiveDemand(state, line) > 0
            && Issued(state, line.Id) >= EffectiveDemand(state, line));

    public static string Status(ProductionTrackingState state)
    {
        if (!IsActive(state)) return FlowStatusText(state);
        return OperationalStatus(state);
    }

    internal static string OperationalStatus(ProductionTrackingState state)
    {
        if (state.Lines.Any(line => line.ReleaseDemandLimit.HasValue && Assigned(state, line.Id) > EffectiveDemand(state, line)))
            return "变更待处理";
        if (state.Lines.Count > 0 && state.Lines.All(line => EffectiveDemand(state, line) == 0)
            && (state.Lines.Any(line => line.ReleaseDemandLimit.HasValue) || state.DemandCancellations.Count > 0))
            return "变更已结案";
        if (state.ReceivedAt is null) return "待接收";
        if (state.Lots.Any(lot => lot.Frozen && (state.FlowMode != "DepartmentHandover" || ProductionDepartmentFlow.Outstanding(state, lot) > 0) && !state.RevisionDecisions.Any(decision =>
                decision.OldLotId == lot.Id && decision.ChangedReleasePackageId == lot.FrozenByReleasePackageId)))
            return "变更待处理";
        if (state.Lines.Count == 0) return "无新增生产需求";
        if (state.Lines.Any(line => Unassigned(state, line) > 0
            && state.Lots.Any(lot => lot.LineId == line.Id && Total(state, lot.Id, "Scrap") + Total(state, lot.Id, "TaskCancelled") > 0)))
            return "数量不足，待补齐";
        if (state.FlowMode == "DepartmentHandover" && state.Lines.All(line => Issued(state, line.Id) >= EffectiveDemand(state, line)))
            return state.DemandCancellations.Count > 0 || state.Movements.Any(m => m.Kind is "Cancelled" or "Transferred") ? "变更已结案"
                : state.Lots.All(lot => lot.Route == "Self") ? "领料完成" : "已完结";
        if (state.FlowMode == "DepartmentHandover")
        {
            if (state.Lots.Count == 0) return "待分配";
            if (state.Lines.Any(line => NeedsAllocation(state, line))) return "部分分配";
            var stages = state.Lots.Select(lot => ProductionFlowRules.Stage(state, lot)).Distinct().ToArray();
            return stages.Length == 1 ? stages[0] : "分批流转";
        }
        if (state.Lines.All(line => Issued(state, line.Id) >= EffectiveDemand(state, line)))
            return state.DemandCancellations.Count > 0 || state.Movements.Any(item => item.Kind is "Transferred" or "Cancelled")
                ? "变更已结案" : "已完结";
        if (state.Lines.Count > 0 && IssuedLines(state) == state.Lines.Count) return "已完结";
        if (state.Lines.Count > 0 && QualifiedLines(state) == state.Lines.Count) return "已齐套待领用";
        if (state.Lots.Count == 0) return "待分配";
        if (state.Lines.Any(line => NeedsAllocation(state, line))) return "部分分配";
        if (state.Movements.Any(item => item.Kind is "Start" or "MachiningCompleted" or "Packed" or "ExternalDelivered" or "QualityReceived" or "Pass" or "Issue")) return "执行中";
        if (state.Lots.Any(lot => lot.Route == "Self" && lot.Schedule.Count == 0 && ProductionFlowRules.Received(state, lot) <= 0)) return "待生产签收";
        if (state.Lots.Any(lot => lot.Route == "Self" && lot.Schedule.Count == 0)) return "待排产";
        return state.Lots.All(lot => lot.Route == "External") ? "外协待交货" : "已排产待执行";
    }

    public static bool HasUnassignedDemand(ProductionTrackingState state) =>
        state.Lines.Any(line => Unassigned(state, line) > 0 && Issued(state, line.Id) < EffectiveDemand(state, line));

    public static bool HasUnscheduledProduction(ProductionTrackingState state) =>
        IsActive(state) && (HasUnassignedDemand(state) || state.Lots.Any(lot => lot.Route == "Self" && lot.Schedule.Count == 0
            && ProductionQuantityFlow.Outstanding(state, lot) > 0));

    public static ProductionTrackingSummary Summary(ProductionTrackingState state)
    {
        var remaining = IsActive(state) ? state.Lines.Where(line => Issued(state, line.Id) < EffectiveDemand(state, line)).ToArray() : [];
        var lotsByLine = state.Lots.ToLookup(lot => lot.LineId);
        var unplanned = remaining.Count(line => NeedsAllocation(state, line)
            || lotsByLine[line.Id].Any(lot => !lot.PromisedOn.HasValue));
        var atRisk = remaining.Count(line => line.RequiredOn.HasValue &&
            lotsByLine[line.Id].Any(lot => lot.PromisedOn > line.RequiredOn));
        var forecast = unplanned == 0
            ? remaining.SelectMany(line => lotsByLine[line.Id]).Max(lot => lot.PromisedOn) : null;
        return new(state.ReleasePackageId, state.ProjectId, state.ProjectCode, state.ProjectName,
            state.PackageNumber, state.Scope, state.PublishedAt, Status(state), state.Lines.Count,
            QualifiedLines(state), IssuedLines(state),
            remaining.Count(line => line.Priority == "Urgent"),
            remaining.Count(line => line.Priority == "Priority"),
            remaining.Where(line => line.RequiredOn.HasValue).Select(line => line.RequiredOn).Min(),
            forecast, atRisk, unplanned, state.Lines.Sum(line => line.RequiredQuantity))
        {
            ReceivedAt = state.ReceivedAt,
            FlowStatus = state.FlowStatus,
            HasUnscheduledProduction = HasUnscheduledProduction(state)
        };
    }
}

public sealed partial class ProductionTrackingService(IPdmRepository repository, IProductionTrackingStore store,
    TimeProvider clock, ProductionDrawingService drawings, ProductionSupplierService? suppliers = null,
    ProductionScanService? scan = null, IReleaseDeliveryStore? deliveryStore = null, IMaterialRepository? materials = null,
    IProjectOplStorage? supplyFiles = null) : IProductionTrackingObserver
{
    private readonly ProductionScanService scanService = scan ?? new(repository, store, clock);
    private static bool TrackedScope(ReleaseScope scope) => scope is ReleaseScope.NonStandardLongLead
        or ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement or ReleaseScope.Nameplate;

    public async Task<ProductionTrackingRecord> CancelUnassignedDemandAsync(Guid id, CancelUnassignedProductionDemand input,
        string actor, UserRole role, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || input.Quantity <= 0 || string.IsNullOrWhiteSpace(input.Reason))
            throw new PdmRuleException("请填写大于零的取消数量及需求取消原因。");
        var current = await FindAsync(id, actor, role, ct);
        var permissions = await scanService.ControlPermissionsAsync(current.State.ProjectId, actor, ct);
        // 按发布包实际归属检查流程控制及分配权限，支持权限中心指定项目授权。
        RequireFlowControl(permissions);
        RequireControlAssignment(permissions);
        return await MutateAsync(id, actor, role, state =>
        {
            if (state.DemandCancellations.FirstOrDefault(item => item.RequestId == input.RequestId) is { } existing)
            {
                if (existing.LineId != input.LineId || existing.Quantity != input.Quantity || existing.Actor != actor || existing.Reason != input.Reason.Trim())
                    throw new PdmConflictException("本次操作编号已用于其他需求取消记录，请刷新后重试。");
                return state;
            }
            var line = state.Lines.FirstOrDefault(item => item.Id == input.LineId) ?? throw new PdmNotFoundException("生产物料不存在。");
            U9UnitCatalog.RequireWholeQuantity(input.Quantity, line.Unit, "取消未分配数量");
            if (input.Quantity > ProductionTrackingRules.Unassigned(state, line))
                throw new PdmRuleException("取消数量超过未分配需求；已分配数量请在对应批次按实际环节处理。");
            return state with { DemandCancellations = state.DemandCancellations.Append(new(input.RequestId, input.LineId,
                input.Quantity, input.Reason.Trim(), actor, clock.GetUtcNow()) { ReductionPackageId = line.ReductionPackageId }).ToArray() };
        }, ct);
    }

    private async Task<Project> RequireProjectAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct)
            ?? throw new PdmNotFoundException("项目不存在。");
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, ct))
            throw new UnauthorizedAccessException("没有查看该项目生产资料的权限。");
        if (project.OrganizationId is Guid companyId &&
            TenantContext.CompanyId is Guid activeCompany && activeCompany != companyId)
            throw new UnauthorizedAccessException("当前公司无权访问该项目生产资料。");
        return project;
    }

    private async Task RequirePermissionAsync(string actor, UserRole role, string permission, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, permission, ct))
            throw new UnauthorizedAccessException("没有执行此生产操作的权限。");
    }

    public async Task PublishedAsync(Guid releasePackageId, CancellationToken ct)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, ct);
        if (package is null || package.State != ReleasePackageState.Published || !TrackedScope(package.Scope)
            || package.PublishedAt is null || package.PublishedAt.Value < await store.ActivationAtAsync(ct)) return;
        var project = await repository.FindProjectAsync(package.ProjectId, ct)
            ?? throw new PdmNotFoundException("项目不存在。");
        await EnsureProjectAsync(project, ct);
    }

    public async Task<IReadOnlyList<ProductionTrackingProject>> ListAsync(string actor, UserRole role, CancellationToken ct, bool selfOnly = false, bool externalOnly = false, bool executionOnly = false)
    {
        var view = StatusPermission(selfOnly, externalOnly, executionOnly);
        if (!await repository.HasUserPermissionAsync(actor, role, view, ct)
            && (!AllowsLegacyStatus(view) || !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionStatusView, ct))) return [];
        var projects = await repository.ListProjectNavigationForUserAsync(actor, role, ct);
        var result = new List<ProductionTrackingProject>();
        foreach (var group in projects.Where(project => HasStatusPermission(project, view)).Chunk(8))
        {
            var batch = await Task.WhenAll(group.Select(async project =>
            {
                var releases = await repository.ListReleasePackagesAsync(project.Id, ct);
                var releasesById = releases.ToDictionary(item => item.Id);
                var packages = await EnsureProjectAsync(project, ct, releases);
                var summaries = new List<ProductionTrackingSummary>();
                foreach (var record in packages)
                {
                    var state = record.State;
                    var projection = selfOnly ? ProductionTrackingRules.SelfProduction(state)
                        : externalOnly ? ProductionTrackingRules.ExternalProduction(state) : state;
                    if (projection is null && selfOnly && project.EffectiveProjectPermissions.Contains(PermissionCodes.ProductionStatusView)
                        && ProductionTrackingRules.HasUnassignedDemand(state))
                        projection = state;
                    if (projection is null) continue;
                    releasesById.TryGetValue(state.ReleasePackageId, out var release);
                    summaries.Add(ProductionTrackingRules.Summary(projection) with
                    {
                        AllowedPackageActions = view == ProductionCenterPermissions.TrackingView
                            ? PackageActions(state, project.EffectiveProjectPermissions) : [],
                        HasUnscheduledProduction = ProductionTrackingRules.HasUnscheduledProduction(state),
                        DrawingDocumentCount = release is { DrawingDocumentCount: 0, DrawingReview.Items.Count: > 0 }
                            ? release.DrawingReview.Items.Count : release?.DrawingDocumentCount,
                        HasReleaseAttention = ProductionTrackingRules.IsActive(state) && release is not null
                            && ReleasePreviewPolicy.RequiresConversion(release)
                            && (release.PreviewState is ReleasePreviewState.Pending or ReleasePreviewState.WaitingForServer or ReleasePreviewState.Running or ReleasePreviewState.Failed)
                    });
                }
                return summaries.Count == 0 ? null : new ProductionTrackingProject(project.Id,
                    project.Code, project.Name,
                    summaries);
            }));
            result.AddRange(batch.OfType<ProductionTrackingProject>());
        }
        return result;
    }

    private static string StatusPermission(bool selfOnly, bool externalOnly, bool executionOnly = false)
    {
        if (selfOnly && externalOnly || executionOnly && (selfOnly || externalOnly))
            throw new PdmRuleException("请分别查看自制追溯、外协追溯或生产执行。");
        if (executionOnly) return ProductionCenterPermissions.ExecutionView;
        if (selfOnly) return ProductionCenterPermissions.SelfView;
        if (externalOnly) return ProductionCenterPermissions.ExternalView;
        return ProductionCenterPermissions.TrackingView;
    }

    private static bool AllowsLegacyStatus(string view) =>
        view is ProductionCenterPermissions.TrackingView or ProductionCenterPermissions.SelfView or ProductionCenterPermissions.ExternalView;

    private static bool HasStatusPermission(Project project, string view) =>
        (TenantContext.CompanyId is not Guid company || project.OrganizationId == company)
        && CanReadStatus(project.EffectiveProjectPermissions, view);

    private static bool CanReadStatus(IReadOnlyCollection<string> permissions, string view) =>
        permissions.Contains(view) || AllowsLegacyStatus(view) && permissions.Contains(PermissionCodes.ProductionStatusView);

    private enum ReleaseReadAccess { ProjectContent, Status, StatusOrOperation }

    private static readonly string[] OperationReadPermissions = [
        PermissionCodes.ProductionAssign, PermissionCodes.ProductionSchedule, PermissionCodes.ProductionExecute,
        PermissionCodes.ProductionInspect, PermissionCodes.ProductionIssue, PermissionCodes.ProductionFlowControl,
        PermissionCodes.ProductionDrawingManage, ProductionMobilePermissions.Use,
        PermissionCodes.ProductionTrackingManage, PermissionCodes.ProductionPackageCancel
    ];

    public Task<ProductionTrackingRecord> FindAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken ct) =>
        ReadReleaseAsync(releasePackageId, actor, role, ReleaseReadAccess.ProjectContent, ct);

    public Task<ProductionTrackingRecord> FindStatusAsync(Guid releasePackageId, string actor, UserRole role,
        CancellationToken ct, bool selfOnly = false, bool externalOnly = false) =>
        ReadReleaseAsync(releasePackageId, actor, role, ReleaseReadAccess.Status, ct, StatusPermission(selfOnly, externalOnly));

    public Task<ProductionTrackingRecord> FindSharedReleaseAsync(Guid releasePackageId, string actor, UserRole role, CancellationToken ct) =>
        ReadReleaseAsync(releasePackageId, actor, role, ReleaseReadAccess.StatusOrOperation, ct);

    private async Task<ProductionTrackingRecord> ReadReleaseAsync(Guid releasePackageId, string actor, UserRole role, ReleaseReadAccess access, CancellationToken ct, string view = PermissionCodes.ProductionStatusView)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, ct)
            ?? throw new PdmNotFoundException("发布包不存在。");
        var project = access == ReleaseReadAccess.ProjectContent
            ? await RequireProjectAsync(package.ProjectId, actor, role, ct)
            : await RequireReleaseReadAsync(package.ProjectId, actor, access, ct, view);
        await EnsureProjectAsync(project, ct);
        var record = await store.FindAsync(releasePackageId, ct);
        var result = await scanService.ApplyFlowAsync(record ?? throw new PdmNotFoundException("该发布包尚未纳入生产跟踪。"), ct);
        if (access == ReleaseReadAccess.Status && !project.EffectiveProjectPermissions.Contains(PermissionCodes.ProductionStatusView))
        {
            var projected = view switch
            {
                ProductionCenterPermissions.ExternalView => ProductionTrackingRules.ExternalProduction(result.State),
                ProductionCenterPermissions.SelfView => ProductionTrackingRules.SelfProduction(result.State),
                _ => result.State
            };
            if (projected is null) throw new PdmNotFoundException("该发布包没有当前页签可查看的生产批次。");
            result = result with { State = projected };
        }
        return WithDrawingRevisions(result, package);
    }

    private static ProductionTrackingRecord WithDrawingRevisions(ProductionTrackingRecord result, ReleasePackage package)
    {
        var frozen = ProductionDrawingQuantities.FrozenItems(package);
        return result with { State = result.State with { Lines = result.State.Lines.Select(line =>
        {
            var source = frozen.FirstOrDefault(item => line.SourceBomItemIds.Contains(item.Id));
            return line with { DisplayRevision = source is null || !DrawingRevision.IsWork(line.Revision)
                ? DrawingRevision.Display(line.Revision) : BomDrawingRevision.ForPackage(source, package) };
        }).ToArray() } };
    }

    private async Task<Project> RequireReleaseReadAsync(Guid projectId, string actor, ReleaseReadAccess access, CancellationToken ct, string view)
    {
        var context = await AuthorizationPolicy.CreateContextAsync(repository, projectId, actor, ct);
        if (context is not null)
        {
            var settings = await repository.GetAuthorizationSettingsAsync(ct);
            var permissions = AuthorizationPolicy.Decisions(settings, context).Where(decision => decision.Allowed).Select(decision => decision.Permission).ToHashSet();
            if (CanReadStatus(permissions, view) || access == ReleaseReadAccess.StatusOrOperation
                && permissions.Contains(PermissionCodes.ProjectContentView) && OperationReadPermissions.Any(permissions.Contains))
                return context.Project with { EffectiveProjectPermissions = permissions.ToArray() };
        }
        throw new UnauthorizedAccessException("当前账号无权查看该项目的生产状态，请核对权限中心的授权范围。");
    }

    internal Task<string> ManufacturingStampAsync(Guid projectId, Guid companyId, DateOnly day, CancellationToken ct) =>
        store.ManufacturingStampAsync(projectId, companyId, day, ct);

    internal async Task<IReadOnlyList<ProductionTrackingRecord>> ProcurementAsync(Guid projectId, string actor, UserRole role, CancellationToken ct)
    {
        var project = await repository.FindProjectAsync(projectId, ct) ?? throw new PdmNotFoundException("项目不存在。");
        // This projection uses the existing procurement view permission, without granting manufacturing operations.
        if (!await repository.HasProjectReadAccessAsync(projectId, actor, role, ct)
            || project.OrganizationId is Guid company && TenantContext.CompanyId is Guid active && company != active)
            throw new UnauthorizedAccessException("当前用户没有项目采购跟踪查看权限。");
        return await EnsureProjectAsync(project, ct);
    }

    public async Task<ProductionSupplierChoices> ExternalSupplierChoicesAsync(Guid releasePackageId,
        string actor, UserRole role, CancellationToken ct, bool requireStatusView = false, bool externalOnly = false)
    {
        var record = await ReadReleaseAsync(releasePackageId, actor, role,
            requireStatusView ? ReleaseReadAccess.Status : ReleaseReadAccess.StatusOrOperation, ct, StatusPermission(false, externalOnly));
        return suppliers is null ? new(record.State.CompanyId, [], [])
            : await suppliers.TrackingChoicesAsync(record.State, ct);
    }

    public async Task<ProductionTrackingState> PreviewExistingAsync(Guid releasePackageId,
        string actor, UserRole role, CancellationToken ct)
    {
        var package = await repository.FindReleasePackageAsync(releasePackageId, ct)
            ?? throw new PdmNotFoundException("发布包不存在。");
        var project = await RequireProjectAsync(package.ProjectId, actor, role, ct);
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        if (package.State != ReleasePackageState.Published || !TrackedScope(package.Scope))
            throw new PdmRuleException("只有已生效的非标件发布包可以纳入生产跟踪。");
        if (await store.FindAsync(releasePackageId, ct) is not null)
            throw new PdmRuleException("该发布包已纳入生产跟踪，请直接查看现有记录。");
        if (package.PublishedAt is DateTimeOffset published && published >= await store.ActivationAtAsync(ct)
            && !(await TrackingPolicyAsync(project.OrganizationId ?? TenantContext.CompanyId ?? Guid.Empty, ct))(published))
            throw new PdmRuleException("该发布包发布时已转线下执行，请在发布跟踪的线下执行列表中重新纳入。");
        return BuildInitial(project, package, await repository.ListReleasePackagesAsync(project.Id, ct),
            (await store.ListProjectAsync(project.Id, ct)).Select(item => item.State).ToArray());
    }

    public async Task<ProductionTrackingRecord> IncludeExistingAsync(Guid releasePackageId,
        IncludeExistingProductionRelease input, string actor, UserRole role, CancellationToken ct)
    {
        var initial = await PreviewExistingAsync(releasePackageId, actor, role, ct);
        if (input.VerifiedAt == default || input.VerifiedAt > clock.GetUtcNow()
            || string.IsNullOrWhiteSpace(input.VerificationNote))
            throw new PdmRuleException("纳入旧发布包前，必须填写核对时间和核对说明。");
        var keys = initial.Lines.Select(line => line.MaterialKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var verified = input.VerifiedMaterialKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!keys.SetEquals(verified) || input.VerifiedMaterialKeys.Count != verified.Count)
            throw new PdmRuleException("必须逐项核对本发布包所有物料的当前数量和生产环节。");
        if (!input.Received && input.Lots.Count > 0)
            throw new PdmRuleException("未接收的发布包不能登记期初生产批次。");
        var lots = new List<ProductionLot>();
        var movements = new List<ProductionMovement>();
        foreach (var opening in input.Lots)
        {
            var line = initial.Lines.FirstOrDefault(item => item.MaterialKey == opening.MaterialKey)
                ?? throw new PdmRuleException("期初批次对应的物料不在本次发布包中。");
            if (opening.Quantity <= 0 || opening.Route is not ("Self" or "External"))
                throw new PdmRuleException("期初批次必须填写正数数量及自制或外协方式。");
            U9UnitCatalog.RequireWholeQuantity(opening.Quantity, line.Unit, "期初批次数量");
            if (opening.Route == "External" && string.IsNullOrWhiteSpace(opening.Supplier))
                throw new PdmRuleException("外协期初批次必须核对供应商。");
            var stages = opening.Route == "Self"
                ? new[] { "Unstarted", "Started", "MachiningCompleted", "Packed", "QualityReceived", "Passed", "Issued" }
                : new[] { "Unstarted", "ExternalDelivered", "QualityReceived", "Passed", "Issued" };
            var stage = Array.IndexOf(stages, opening.Stage);
            if (stage < 0) throw new PdmRuleException("期初批次的生产环节与自制或外协方式不匹配。");
            if (opening.Stage == "Issued" && string.IsNullOrWhiteSpace(opening.Recipient))
                throw new PdmRuleException("已领用的期初批次必须核对实际领料人。");
            var lot = new ProductionLot(Guid.NewGuid(), line.Id, opening.Route, opening.Quantity,
                opening.Supplier?.Trim(), opening.Assignee?.Trim(), opening.PromisedOn, null, null, 0);
            lots.Add(lot);
            for (var index = 1; index <= stage; index++)
            {
                var kind = stages[index] switch
                {
                    "Started" => "Start", "Passed" => "Pass", "Issued" => "Issue",
                    var value => value
                };
                movements.Add(new ProductionMovement(Guid.NewGuid(), Guid.NewGuid(), lot.Id, kind,
                    opening.Quantity, actor, input.VerifiedAt,
                    $"期初核对：{input.VerificationNote.Trim()}", kind == "Issue" ? opening.Recipient?.Trim() : null));
            }
        }
        foreach (var line in initial.Lines)
            if (lots.Where(lot => lot.LineId == line.Id).Sum(lot => lot.Quantity) > line.RequiredQuantity)
                throw new PdmRuleException($"{line.DrawingNumber} 的期初批次数量超过本包需求，请核对。");
        var state = initial with
        {
            Lots = lots, Movements = movements,
            ReceivedAt = input.Received ? input.VerifiedAt : null,
            ReceivedBy = input.Received ? actor : null
        };
        return await store.CreateAsync(state, ct);
    }

    private async Task<IReadOnlyList<ProductionTrackingRecord>> EnsureProjectAsync(Project project, CancellationToken ct, IReadOnlyList<ReleasePackage>? releasePackages = null)
    {
        var packages = (releasePackages ?? await repository.ListReleasePackagesAsync(project.Id, ct))
            .Where(item => item.State == ReleasePackageState.Published && TrackedScope(item.Scope))
            .OrderBy(item => item.PublishedAt).ThenBy(item => item.CreatedAt).ThenBy(item => item.Number, StringComparer.Ordinal).ToArray();
        var records = (await store.ListProjectAsync(project.Id, ct)).ToDictionary(item => item.State.ReleasePackageId);
        var activatedAt = await store.ActivationAtAsync(ct);
        Func<DateTimeOffset, bool>? enabledAt = null;
        foreach (var package in packages)
        {
            if (!records.ContainsKey(package.Id))
            {
                if (package.PublishedAt is not DateTimeOffset published || published < activatedAt) continue;
                var initial = BuildInitial(project, package, packages, records.Values.Select(item => item.State).ToArray());
                enabledAt ??= await TrackingPolicyAsync(initial.CompanyId, ct);
                records[package.Id] = await store.CreateAsync(enabledAt(published) ? initial : AutomaticOffline(initial), ct);
            }
            var items = ProductionDrawingQuantities.FrozenItems(package);
            var current = records[package.Id];
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var lines = current.State.Lines.Select(line =>
                {
                    var item = items.FirstOrDefault(item => line.SourceBomItemIds.Contains(item.Id))
                        ?? items.FirstOrDefault(item => string.Equals(BomReleaseAggregation.MaterialKey(item),
                            line.MaterialKey, StringComparison.OrdinalIgnoreCase));
                    return item is null ? line : line with
                    {
                        DrawingNumber = item.Specification?.Trim() ?? string.Empty,
                        MaterialCode = item.DrawingNumber, Name = item.Name, NameplateContent = item.NameplateContent
                    };
                }).ToArray();
                if (lines.SequenceEqual(current.State.Lines)) { records[package.Id] = current; break; }
                var updated = current with { State = current.State with { Lines = lines }, RowVersion = current.RowVersion + 1 };
                if (await store.SaveAsync(updated, current.RowVersion, ct)) { records[package.Id] = updated; break; }
                current = await store.FindAsync(package.Id, ct)
                    ?? throw new PdmNotFoundException("发布跟踪单不存在。");
                if (attempt == 7) throw new PdmConflictException("生产记录正在更新，请刷新后重试。");
            }
        }
        foreach (var formal in packages.Where(item => item.Scope == ReleaseScope.NonStandardWithDrawing))
        {
            var earlierLongLead = EarlierLongLeadIds(formal, packages);
            var formalKeys = ProductionDrawingQuantities.FrozenItems(formal)
                .Select(BomReleaseAggregation.MaterialKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var longLead in records.Values.Where(item => item.State.Scope == ReleaseScope.NonStandardLongLead
                         && item.State.FormalReleasePackageId is null
                         && earlierLongLead.Contains(item.State.ReleasePackageId)
                         && item.State.Lines.Any(line => formalKeys.Contains(line.MaterialKey))).ToArray())
            {
                var current = longLead;
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    var updated = current with { State = current.State with { FormalReleasePackageId = formal.Id },
                        RowVersion = current.RowVersion + 1 };
                    if (await store.SaveAsync(updated, current.RowVersion, ct)) { records[current.State.ReleasePackageId] = updated; break; }
                    current = await store.FindAsync(current.State.ReleasePackageId, ct)
                        ?? throw new PdmNotFoundException("长交期生产记录不存在。");
                    if (current.State.FormalReleasePackageId.HasValue) { records[current.State.ReleasePackageId] = current; break; }
                    if (attempt == 7) throw new PdmConflictException("长交期生产记录正在更新，请刷新后重试。");
                }
            }
        }
        await RouteRevisionRemaindersAsync(packages, records, ct);
        var limits = DemandLimits(packages, records);
        foreach (var (id, record) in records.ToArray())
        {
            var lines = record.State.Lines.Select(line => ApplyLimit(line, limits)).ToArray();
            if (lines.SequenceEqual(record.State.Lines)) continue;
            var updated = record with { State = record.State with { Lines = lines }, RowVersion = record.RowVersion + 1 };
            if (!await store.SaveAsync(updated, record.RowVersion, ct))
                throw new PdmConflictException("生产需求已更新，请刷新后重试。");
            records[id] = updated;
        }
        foreach (var change in packages.Where(item => item.Scope is ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardWithDrawing))
        {
            var selected = change.SelectedBomItemIds.ToHashSet();
            var changed = ProductionDrawingQuantities.FrozenItems(change).Where(item => selected.Contains(item.Id)).ToArray();
            var preceding = ReleaseQuantityComparison.PreviousPublishedPackages(change, packages).Where(item => item.Scope is ReleaseScope.NonStandardWithDrawing or ReleaseScope.NonStandardSupplement)
                .OrderByDescending(item => item.PublishedAt).FirstOrDefault();
            var priorItems = preceding is null ? [] : ProductionDrawingQuantities.FrozenItems(preceding);
            var currentItems = ProductionDrawingQuantities.FrozenItems(change);
            var removed = change.ConfirmedRemovedBomItemIds.ToHashSet();
            var priorPackageIds = ReleaseQuantityComparison.PreviousPublishedPackages(change, packages)
                .Where(p => p.Scope != ReleaseScope.Nameplate).Select(p => p.Id).ToHashSet();
            foreach (var previous in records.Values.Where(item => priorPackageIds.Contains(item.State.ReleasePackageId)).ToArray())
            {
                if (previous.State.FlowStatus == "Cancelled") continue;
                var affected = previous.State.Lines.Where(line =>
                {
                    if (line.ReductionPackageId == change.Id || line.SourceBomItemIds.Any(removed.Contains)) return true;
                    if (change.Scope != ReleaseScope.NonStandardSupplement) return false;
                    return changed.Any(item =>
                    {
                        if (!line.SourceTrackingIds.Contains(item.ReleaseTrackingId)
                            && line.MaterialKey != BomReleaseAggregation.MaterialKey(item)) return false;
                        var currentQuantity = currentItems.Where(candidate =>
                            candidate.ReleaseTrackingId == item.ReleaseTrackingId).Sum(change.DemandQuantity);
                        var priorQuantity = priorItems.Where(candidate =>
                            candidate.ReleaseTrackingId == item.ReleaseTrackingId).Sum(candidate => preceding?.DemandQuantity(candidate) ?? candidate.Quantity);
                        return line.Revision != item.Revision || currentQuantity < priorQuantity;
                    });
                }).Select(line => line.Id).ToHashSet();
                if (affected.Count == 0) continue;
                var current = previous;
                for (var attempt = 0; attempt < 8; attempt++)
                {
                    if (current.State.FlowStatus == "Cancelled") break;
                    var lots = current.State.Lots.Select(lot =>
                    {
                        if (!affected.Contains(lot.LineId) ||
                            lot.Frozen && (lot.FrozenByReleasePackageId is not Guid frozenBy || !priorPackageIds.Contains(frozenBy)) ||
                            lot.AllocationBaselineId is Guid baseline && !priorPackageIds.Contains(baseline) ||
                            ProductionTrackingRules.Total(current.State, lot.Id, "Issue")
                                + ProductionTrackingRules.Total(current.State, lot.Id, "Transferred")
                                + ProductionTrackingRules.Total(current.State, lot.Id, "Cancelled")
                                + ProductionTrackingRules.Total(current.State, lot.Id, "TaskCancelled")
                                + ProductionTrackingRules.Total(current.State, lot.Id, "Scrap") >= lot.Quantity ||
                            current.State.RevisionDecisions.Any(decision => decision.OldLotId == lot.Id
                                && !priorPackageIds.Contains(decision.ChangedReleasePackageId))) return lot;
                        return lot with { Frozen = true, FrozenByReleasePackageId = change.Id,
                            FreezeReason = $"发布包 {change.Number} 的图纸或BOM已变更" };
                    }).ToArray();
                    if (lots.SequenceEqual(current.State.Lots)) break;
                    var updated = current with { State = current.State with { Lots = lots },
                        RowVersion = current.RowVersion + 1 };
                    if (await store.SaveAsync(updated, current.RowVersion, ct)) { records[current.State.ReleasePackageId] = updated; break; }
                    current = await store.FindAsync(current.State.ReleasePackageId, ct)
                        ?? throw new PdmNotFoundException("旧版生产记录不存在。");
                    if (attempt == 7) throw new PdmConflictException("图纸变更正在处理，请刷新后重试。");
                }
            }
        }
        var catalog = await store.ScanCatalogAsync(project.OrganizationId ?? TenantContext.CompanyId ?? Guid.Empty, ct);
        return records.Values.Select(item => item with { State = ProductionDepartmentFlow.ApplyCatalog(item.State, catalog) })
            .OrderByDescending(item => item.State.PublishedAt).ToArray();
    }

    private static ProductionLine BuildProductionLine(ReleasePackage package, BomItem[] group, decimal quantity)
    {
        var first = group.MinBy(item => item.Sequence)!;
        var delivery = group.Select(item => package.BomItemDeliveryOverrides.GetValueOrDefault(item.Id))
            .FirstOrDefault(item => item is not null);
        return new(Guid.NewGuid(), BomReleaseAggregation.MaterialKey(first), group.Select(item => item.Id).ToArray(), first.Specification?.Trim() ?? string.Empty,
            first.Name, first.Revision, first.Unit, quantity,
            delivery?.Priority ?? package.DrawingPriority,
            delivery?.RequiredOn ?? package.DrawingRequiredOn, first.Material,
            first.SurfaceTreatment, first.HeatTreatment, first.SourceDocumentId)
        {
            DisplayRevision = BomDrawingRevision.ForPackage(first, package),
            MaterialCode = first.DrawingNumber,
            NameplateContent = first.NameplateContent,
            SourceTrackingIds = group.Select(item => item.ReleaseTrackingId).Distinct().ToArray(),
            SourceVersionId = package.VersionBindings?.FirstOrDefault(binding =>
                binding.DocumentId == first.SourceDocumentId)?.VersionId
        };
    }

    private static HashSet<Guid> EarlierLongLeadIds(ReleasePackage formal, IReadOnlyList<ReleasePackage> history) =>
        ReleaseQuantityComparison.PreviousPublishedPackages(formal, history)
            .Where(p => p.Scope == ReleaseScope.NonStandardLongLead).Select(p => p.Id).ToHashSet();

    private static ProductionTrackingState BuildInitial(Project project, ReleasePackage package,
        IReadOnlyList<ReleasePackage> history, IReadOnlyList<ProductionTrackingState> tracked)
    {
        var items = ProductionDrawingQuantities.FrozenItems(package);
        var comparison = ReleaseQuantityComparison.Build(package,BomKind.NonStandard,history).ToDictionary(item=>item.MaterialKey);
        var earlierLongLead = package.Scope == ReleaseScope.NonStandardWithDrawing
            ? EarlierLongLeadIds(package, history) : [];
        var credits = tracked.Where(item => earlierLongLead.Contains(item.ReleasePackageId))
            .SelectMany(item => item.Lines).ToArray();
        var lines = new List<ProductionLine>();
        foreach (var group in items.GroupBy(BomReleaseAggregation.MaterialKey))
        {
            var first = group.OrderBy(item => item.Sequence).First();
            var total = group.Sum(package.DemandQuantity);
            var trackingIds = group.Select(item => item.ReleaseTrackingId).ToHashSet();
            var prior = package.Scope == ReleaseScope.NonStandardSupplement || package.SetSelection?.Configuration is not null
                ? comparison[group.Key].PreviousBaselineQuantity+comparison[group.Key].EarlyReleasedCredit
                : package.Scope == ReleaseScope.NonStandardWithDrawing
                    ? credits.Where(item => item.MaterialKey == group.Key
                            || item.SourceTrackingIds.Any(trackingIds.Contains)
                                && U9UnitCatalog.NormalizeBomUnit(item.Unit) == U9UnitCatalog.NormalizeBomUnit(first.Unit))
                        .Sum(item => item.RequiredQuantity) : 0;
            var quantity = Math.Max(0, total - prior);
            if (quantity == 0) continue;
            lines.Add(BuildProductionLine(package, group.ToArray(), quantity));
        }
        return new(package.Id, project.Id, project.OrganizationId ?? TenantContext.CompanyId ?? Guid.Empty,
            project.Code, project.Name,
            package.Number, package.Scope, package.PublishedAt ?? DateTimeOffset.UtcNow,
            lines, [], []);
    }

    public async Task<ProductionTrackingRecord> ReceiveAsync(Guid id, Guid requestId, string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        return await MutateAsync(id, actor, role, state => state.ReceivedAt.HasValue ? state
            : state with { ReceivedBy = actor, ReceivedAt = clock.GetUtcNow() }, ct);
    }

    public async Task<ProductionTrackingRecord> AssignAsync(Guid id, AssignProductionLot input, string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        if (input.RequestId == Guid.Empty || input.Quantity <= 0 || input.Route is not ("Self" or "External"))
            throw new PdmRuleException("请选择自制或外协，并填写大于零的分配数量。");
        if (input.Route == "External" && (input.SupplierId.HasValue || suppliers is not null))
        {
            var existing = await FindAsync(id, actor, role, ct);
            ProductionTrackingRules.RequireActive(existing.State);
            if (existing.State.Movements.Any(item => item.RequestId == input.RequestId)) return existing;
            if (suppliers is null) throw new PdmRuleException("供应商台账暂不可用，请联系管理员。");
            var supplier = await suppliers.ResolveAsync(input.SupplierId, input.Supplier, actor, role, ct);
            input = input with { Supplier = supplier.Name, SupplierId = supplier.Id };
        }
        if (input.Route == "External" && (string.IsNullOrWhiteSpace(input.Supplier) || !input.PromisedOn.HasValue))
            throw new PdmRuleException("外协分配必须填写供应商和承诺交期。");
        return await MutateAsync(id, actor, role, state =>
        {
            if (state.Movements.Any(item => item.RequestId == input.RequestId)) return state;
            if (state.ReceivedAt is null) throw new PdmRuleException("请先接收发布包，再分配自制或外协。");
            var line = state.Lines.FirstOrDefault(item => item.Id == input.LineId)
                ?? throw new PdmNotFoundException("生产物料不存在，请刷新发布包明细。");
            U9UnitCatalog.RequireWholeQuantity(input.Quantity, line.Unit, "分配数量");
            if (input.Quantity > ProductionTrackingRules.Unassigned(state, line))
                throw new PdmRuleException("本次分配数量超过当前有效的未分配需求，请核对最新增补或删减记录。");
            var lot = new ProductionLot(Guid.NewGuid(), line.Id, input.Route, input.Quantity,
                input.Route == "External" ? input.Supplier?.Trim() : null, input.Assignee?.Trim(), input.PromisedOn,
                null, null, 0) { SupplierId = input.Route == "External" ? input.SupplierId : null, AllocationBaselineId = line.ReductionPackageId };
            return state with { Lots = state.Lots.Append(lot).ToArray(), Movements = state.Movements
                .Append(new ProductionMovement(Guid.NewGuid(), input.RequestId, lot.Id, "Assigned", input.Quantity,
                    actor, clock.GetUtcNow(), input.Route)).ToArray() };
        }, ct);
    }

    public async Task<ProductionTrackingRecord> UpdateAllocationAsync(Guid id, UpdateProductionLotAllocation input,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        if (input.RequestId == Guid.Empty || input.Quantity <= 0 || input.Route is not ("Self" or "External"))
            throw new PdmRuleException("请选择自制或外协，并填写大于零的分配数量。");
        var current = await FindAsync(id, actor, role, ct);
        ProductionTrackingRules.RequireActive(current.State);
        if (current.State.Movements.Any(item => item.RequestId == input.RequestId)) return current;
        if (current.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("生产分配或流转记录已被修改，请刷新后重新调整。");
        var state = current.State;
        if (state.ReceivedAt is null) throw new PdmRuleException("请先接收发布包，再修改生产分配。");
        var lot = state.Lots.FirstOrDefault(item => item.Id == input.LotId)
            ?? throw new PdmNotFoundException("生产批次不存在，请刷新后重新选择。");
        if (ProductionTrackingRules.AllocationChangeBlockReason(state, lot) is string blocked)
            throw new PdmConflictException(blocked);
        var line = state.Lines.First(item => item.Id == lot.LineId);
        U9UnitCatalog.RequireWholeQuantity(input.Quantity, line.Unit, "修改后的分配数量");
        var otherAssigned = state.Lots.Where(item => item.LineId == line.Id && item.Id != lot.Id)
            .Sum(item => item.Quantity - ProductionTrackingRules.Total(state, item.Id, "TaskCancelled"));
        var scrapped = state.Lots.Where(item => item.LineId == line.Id)
            .Sum(item => ProductionTrackingRules.Total(state, item.Id, "Scrap"));
        if (otherAssigned + input.Quantity > ProductionTrackingRules.EffectiveDemand(state, line) + scrapped)
            throw new PdmRuleException("修改后的分配数量超过物料需求，请保留其他批次已分配的数量。");
        if (input.Route == "External" && (input.SupplierId.HasValue || suppliers is not null))
        {
            if (suppliers is null) throw new PdmRuleException("供应商台账暂不可用，请联系管理员。");
            var supplier = await suppliers.ResolveAsync(input.SupplierId, input.Supplier, actor, role, ct);
            input = input with { Supplier = supplier.Name, SupplierId = supplier.Id };
        }
        if (input.Route == "External" && (string.IsNullOrWhiteSpace(input.Supplier) || !input.PromisedOn.HasValue))
            throw new PdmRuleException("外协分配必须选择供应商并填写承诺日期。");
        var updatedLot = ReallocateLot(lot, input.Route, input.Quantity, input.Supplier,
            input.SupplierId, input.Assignee, input.PromisedOn);
        if (SupplyRules.NonStandard(state.Scope))
            updatedLot = SupplyRules.RecordAllocation(lot, updatedLot, input.RequestId, actor, clock.GetUtcNow(), input.Reason);
        var updated = state with
        {
            Lots = state.Lots.Select(item => item.Id == lot.Id ? updatedLot : item).ToArray(),
            Movements = state.Movements.Append(new ProductionMovement(Guid.NewGuid(), input.RequestId,
                lot.Id, "AllocationChanged", input.Quantity, actor, clock.GetUtcNow(), AllocationNote(lot, updatedLot, input.Reason))
                { ResetsFlow = lot.Route != updatedLot.Route || lot.Quantity != updatedLot.Quantity }).ToArray()
        };
        await RequireAllocationReadyAsync(state, [line.Id], ct);
        var candidate = current with { State = updated, RowVersion = current.RowVersion + 1 };
        if (!await store.SaveAsync(candidate, current.RowVersion, ct))
            throw new PdmConflictException("生产分配或流转记录已被修改，请刷新后重新调整。");
        return candidate;
    }

    public async Task<ProductionTrackingRecord> BatchAllocateAsync(Guid id, BatchProductionAllocation input,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        if (input.RequestId == Guid.Empty || input.LineIds is null || input.LineIds.Count == 0
            || input.Route is not ("Self" or "External"))
            throw new PdmRuleException("请选择物料及自制或外协分配方式。");
        var current = await FindAsync(id, actor, role, ct);
        ProductionTrackingRules.RequireActive(current.State);
        if (current.State.Movements.Any(item => item.RequestId == input.RequestId)) return current;
        if (current.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("生产分配或流转记录已被修改，请刷新后重新批量分配。");
        var state = current.State;
        if (state.ReceivedAt is null) throw new PdmRuleException("请先接收发布包，再批量分配。");
        if (input.Route == "External" && (input.SupplierId.HasValue || suppliers is not null))
        {
            if (suppliers is null) throw new PdmRuleException("供应商台账暂不可用，请联系管理员。");
            var supplier = await suppliers.ResolveAsync(input.SupplierId, input.Supplier, actor, role, ct);
            input = input with { Supplier = supplier.Name, SupplierId = supplier.Id };
        }
        if (input.Route == "External" && (string.IsNullOrWhiteSpace(input.Supplier) || !input.PromisedOn.HasValue))
            throw new PdmRuleException("外协分配必须选择供应商并填写承诺日期。");
        var lots = state.Lots.ToList();
        var movements = state.Movements.ToList();
        foreach (var lineId in input.LineIds.Distinct())
        {
            var line = state.Lines.FirstOrDefault(item => item.Id == lineId)
                ?? throw new PdmNotFoundException("所选生产物料不存在，请刷新后重新选择。");
            if (ProductionTrackingRules.EffectiveDemand(state, line) <= 0) throw new PdmRuleException($"{line.DrawingNumber} 的BOM数量为零，无需分配。");
            var lineLots = state.Lots.Where(item => item.LineId == lineId).ToArray();
            if (ProductionTrackingRules.Assigned(state, line.Id) > ProductionTrackingRules.EffectiveDemand(state, line))
                throw new PdmConflictException($"{line.DrawingNumber} 的现有分配超过BOM数量，请先核对已有批次。");
            foreach (var lot in lineLots)
            {
                if (ProductionTrackingRules.AllocationChangeBlockReason(state, lot) is string blocked)
                    throw new PdmConflictException($"{line.DrawingNumber}：{blocked}请取消勾选后重试。");
                U9UnitCatalog.RequireWholeQuantity(lot.Quantity, line.Unit, $"{line.DrawingNumber} 的原批次数量");
                var changed = ReallocateLot(lot, input.Route, lot.Quantity, input.Supplier, input.SupplierId,
                    string.IsNullOrWhiteSpace(input.Assignee) ? lot.Assignee : input.Assignee,
                    input.PromisedOn ?? lot.PromisedOn);
                if (SupplyRules.NonStandard(state.Scope))
                    changed = SupplyRules.RecordAllocation(lot, changed, input.RequestId, actor, clock.GetUtcNow(), input.Reason);
                lots[lots.FindIndex(item => item.Id == lot.Id)] = changed;
                movements.Add(new ProductionMovement(Guid.NewGuid(), input.RequestId, lot.Id, "AllocationChanged",
                    lot.Quantity, actor, clock.GetUtcNow(), AllocationNote(lot, changed, input.Reason)) { ResetsFlow = lot.Route != changed.Route });
            }
            var remaining = ProductionTrackingRules.Unassigned(state, line);
            if (remaining <= 0) continue;
            U9UnitCatalog.RequireWholeQuantity(remaining, line.Unit, $"{line.DrawingNumber} 的待分配数量");
            var added = new ProductionLot(Guid.NewGuid(), lineId, input.Route, remaining,
                input.Route == "External" ? input.Supplier?.Trim() : null, input.Assignee?.Trim(), input.PromisedOn,
                null, null, 0) { SupplierId = input.Route == "External" ? input.SupplierId : null, AllocationBaselineId = line.ReductionPackageId };
            lots.Add(added);
            movements.Add(new ProductionMovement(Guid.NewGuid(), input.RequestId, added.Id, "Assigned", remaining,
                actor, clock.GetUtcNow(), "按发布包BOM数量批量分配" + (string.IsNullOrWhiteSpace(input.Reason) ? "" : $"；原因：{input.Reason.Trim()}")));
        }
        await RequireAllocationReadyAsync(state, input.LineIds, ct);
        var candidate = current with { State = state with { Lots = lots, Movements = movements }, RowVersion = current.RowVersion + 1 };
        if (!await store.SaveAsync(candidate, current.RowVersion, ct))
            throw new PdmConflictException("生产分配或流转记录已被修改，请刷新后重新批量分配。");
        return candidate;
    }

    private static ProductionLot ReallocateLot(ProductionLot lot, string route, decimal quantity,
        string? supplier, Guid? supplierId, string? assignee, DateOnly? promisedOn)
    {
        var clearSchedule = route != lot.Route || quantity != lot.Quantity;
        if (!clearSchedule && lot.Schedule.Count > 0
            && (!promisedOn.HasValue || promisedOn < lot.Schedule.Max(slot => slot.Date)))
            throw new PdmRuleException("保留原排程时，预计完成日期不能为空或早于最后一个排产日期。");
        return lot with
        {
            Route = route, Quantity = quantity,
            Supplier = route == "External" ? supplier?.Trim() : null,
            SupplierId = route == "External" ? supplierId : null,
            Assignee = assignee?.Trim(), PromisedOn = promisedOn,
            Schedule = clearSchedule ? [] : lot.Schedule,
            ResourceGroupId = clearSchedule ? null : lot.ResourceGroupId,
            PlannedOn = clearSchedule ? null : lot.PlannedOn,
            EstimatedHours = clearSchedule ? 0 : lot.EstimatedHours
        };
    }

    private static string AllocationNote(ProductionLot lot, ProductionLot updatedLot, string? reason)
    {
        string RouteName(string route) => route == "Self" ? "自制" : "外协";
        return $"{RouteName(lot.Route)} {lot.Quantity} → {RouteName(updatedLot.Route)} {updatedLot.Quantity}；"
            + $"供应商：{lot.Supplier ?? "—"} → {updatedLot.Supplier ?? "—"}；负责人：{lot.Assignee ?? "—"} → {updatedLot.Assignee ?? "—"}；"
            + $"承诺日期：{lot.PromisedOn?.ToString("yyyy-MM-dd") ?? "未设置"} → {updatedLot.PromisedOn?.ToString("yyyy-MM-dd") ?? "未设置"}；"
            + (updatedLot.Schedule.Count == 0 && lot.Schedule.Count > 0 ? "原排程已清空并释放工时；" : "")
            + (string.IsNullOrWhiteSpace(reason) ? "" : $"原因：{reason.Trim()}");
    }

    public async Task<ProductionTrackingRecord> UpdateDeliveryAsync(Guid id, UpdateProductionLineDelivery input,
        string actor, UserRole role, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct)
            && !await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionDrawingManage, ct))
            throw new UnauthorizedAccessException("没有调整生产交期和紧急程度的权限。");
        if (input.RequestId == Guid.Empty || input.Priority is not ("Normal" or "Priority" or "Urgent")
            || string.IsNullOrWhiteSpace(input.Reason))
            throw new PdmRuleException("请选择普通、加急或紧急，并填写调整原因。");
        return await MutateAsync(id, actor, role, state =>
        {
            if (state.DeliveryAdjustments.Any(item => item.RequestId == input.RequestId)) return state;
            if (!state.Lines.Any(item => item.Id == input.LineId))
                throw new PdmNotFoundException("生产物料不存在。");
            return state with
            {
                Lines = state.Lines.Select(item => item.Id == input.LineId
                    ? item with { Priority = input.Priority, RequiredOn = input.RequiredOn } : item).ToArray(),
                DeliveryAdjustments = state.DeliveryAdjustments.Append(new ProductionLineAdjustment(Guid.NewGuid(),
                    input.RequestId, input.LineId, input.Priority, input.RequiredOn,
                    input.Reason.Trim(), actor, clock.GetUtcNow())).ToArray()
            };
        }, ct);
    }

    public async Task<ProductionTrackingRecord> UpdateLotPromiseAsync(Guid id, UpdateProductionLotPromise input,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct);
        if (input.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(input.Reason))
            throw new PdmRuleException("调整供应商承诺交期时必须填写原因。");
        return await MutateAsync(id, actor, role, state =>
        {
            if (state.Movements.Any(item => item.RequestId == input.RequestId)) return state;
            var lot = state.Lots.FirstOrDefault(item => item.Id == input.LotId)
                ?? throw new PdmNotFoundException("生产批次不存在。");
            if (lot.Route != "External") throw new PdmRuleException("供应商承诺交期只适用于外协批次。");
            return state with
            {
                Lots = state.Lots.Select(item => item.Id != lot.Id ? item :
                    SupplyRules.NonStandard(state.Scope)
                        ? SupplyRules.RecordAllocation(item, item with { PromisedOn = input.PromisedOn }, input.RequestId, actor, clock.GetUtcNow(), input.Reason)
                        : item with { PromisedOn = input.PromisedOn }).ToArray(),
                Movements = state.Movements.Append(new ProductionMovement(Guid.NewGuid(), input.RequestId,
                    lot.Id, "PromiseChanged", 0, actor, clock.GetUtcNow(), input.Reason.Trim())).ToArray()
            };
        }, ct);
    }

    public async Task<ProductionTrackingRecord> ResolveRevisionAsync(Guid oldReleasePackageId,
        ResolveProductionRevision input, string actor, UserRole role, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || string.IsNullOrWhiteSpace(input.Reason)
            || input.Action is not ("ContinueOld" or "CancelRemaining" or "TransferNew"))
            throw new PdmRuleException("请选择旧版继续、取消剩余数量或转新版返工，并填写处置原因。");
        var changedPackage = await repository.FindReleasePackageAsync(input.ChangedReleasePackageId, ct)
            ?? throw new PdmNotFoundException("变更发布包不存在。");
        var previous = await FindAsync(oldReleasePackageId, actor, role, ct);
        var selectedLot = previous.State.Lots.FirstOrDefault(item => item.Id == input.LotId)
            ?? throw new PdmNotFoundException("旧版生产批次不存在。");
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionAssign, ct)
            && (selectedLot.Route != "Self" || !await repository.HasUserPermissionAsync(
                actor, role, PermissionCodes.ProductionSchedule, ct)))
            throw new UnauthorizedAccessException("没有处理该图纸变更生产批次的权限。");
        if (changedPackage.ProjectId != previous.State.ProjectId || changedPackage.State != ReleasePackageState.Published
            || changedPackage.Scope is not (ReleaseScope.NonStandardSupplement or ReleaseScope.NonStandardWithDrawing))
            throw new PdmRuleException("请选择同一项目已生效的非标件变更发布包。");
        for (var attempt = 0; attempt < 8; attempt++)
        {
            // 整包暂停仍需处理已冻结的变更，已转线下或整包取消后仅允许查阅。
            if (previous.State.FlowStatus != "Paused") ProductionTrackingRules.RequireActive(previous.State);
            if (previous.State.RevisionDecisions.FirstOrDefault(item => item.RequestId == input.RequestId) is { } earlier)
            {
                if (earlier.OldLotId != input.LotId || earlier.ChangedReleasePackageId != changedPackage.Id || earlier.Actor != actor
                    || earlier.Action != input.Action || earlier.Reason != input.Reason.Trim()
                    || input.Action == "CancelRemaining" && earlier.Quantity != input.Quantity)
                    throw new PdmConflictException("本次操作编号已用于其他变更处置，请刷新后再试。");
                return previous;
            }
            var lot = previous.State.Lots.FirstOrDefault(item => item.Id == input.LotId)
                ?? throw new PdmNotFoundException("旧版生产批次不存在。");
            if (!lot.Frozen || lot.FrozenByReleasePackageId != changedPackage.Id)
                throw new PdmConflictException("该批次不在当前变更包的待处置范围内，请刷新页面。");
            var oldLine = previous.State.Lines.Single(item => item.Id == lot.LineId);
            if (input.Action == "ContinueOld" && oldLine.SourceDocumentId is Guid sourceId &&
                (await repository.FindDocumentAsync(sourceId, ct))?.State == DocumentLifecycleState.Obsolete)
                throw new PdmConflictException("旧版图档已作废，不能继续按旧版生产。");
            var remaining = ProductionTrackingRules.OutstandingForChange(previous.State, lot);
            var excess = ProductionTrackingRules.Assigned(previous.State, oldLine.Id) - ProductionTrackingRules.EffectiveDemand(previous.State, oldLine);
            if (excess > 0 && input.Action != "CancelRemaining")
                throw new PdmConflictException($"当前分配超出新需求 {excess:0.###}，请先取消超量部分并核对已领用记录。");
            if (remaining <= 0) throw new PdmConflictException("该批次已无待处置数量。");
            var dispositionQuantity = input.Action == "CancelRemaining" ? input.Quantity ?? 0 : remaining;
            if (input.Action == "CancelRemaining" && (dispositionQuantity <= 0 || dispositionQuantity > remaining))
                throw new PdmRuleException("请填写大于零且不超过剩余数量的本次取消数量。");
            if (input.Action != "ContinueOld")
                U9UnitCatalog.RequireWholeQuantity(dispositionQuantity, oldLine.Unit, "变更处置数量");
            var now = clock.GetUtcNow();
            var decision = new ProductionRevisionDecision(input.RequestId, lot.Id, changedPackage.Id,
                input.Action, input.Action == "ContinueOld" ? 0 : dispositionQuantity,
                input.Reason.Trim(), actor, now);
            var keepFrozen = input.Action == "CancelRemaining" && dispositionQuantity < remaining && dispositionQuantity < excess;
            var disposed = input.Action == "ContinueOld" ? previous.State : DisposeRevisionRemainder(previous.State, lot, decision);
            var previousState = disposed with
            {
                Lots = disposed.Lots.Select(item => item.Id == lot.Id ? item with
                {
                    Frozen = keepFrozen, FreezeReason = keepFrozen ? item.FreezeReason : null, FrozenByReleasePackageId = keepFrozen ? changedPackage.Id : null
                } : item).ToArray(),
                RevisionDecisions = previous.State.RevisionDecisions.Append(decision).ToArray()
            };
            var previousUpdate = previous with { State = previousState, RowVersion = previous.RowVersion + 1 };
            if (input.Action != "TransferNew")
            {
                if (await store.SaveAsync(previousUpdate, previous.RowVersion, ct)) return previousUpdate;
            }
            else
            {
                var current = await FindAsync(changedPackage.Id, actor, role, ct);
                ProductionTrackingRules.RequireActive(current.State);
                if (current.State.ReceivedAt is null)
                    throw new PdmRuleException("请先由供应链接收新版发布包，再转移旧版剩余生产数量。");
                var item = ProductionDrawingQuantities.FrozenItems(changedPackage).FirstOrDefault(candidate =>
                    oldLine.SourceTrackingIds.Contains(candidate.ReleaseTrackingId)
                    || BomReleaseAggregation.MaterialKey(candidate) == oldLine.MaterialKey);
                if (item is null) throw new PdmRuleException("新版发布包没有对应物料，请选择取消剩余数量并确认后续需求。");
                var key = BomReleaseAggregation.MaterialKey(item);
                var existing = current.State.Lines.FirstOrDefault(line => line.MaterialKey == key
                    && line.Revision == item.Revision);
                U9UnitCatalog.RequireWholeQuantity(remaining, existing?.Unit ?? item.Unit, "转新版数量");
                var transferred = existing is null
                    ? new ProductionLine(Guid.NewGuid(), key, [item.Id], item.Specification?.Trim() ?? string.Empty, item.Name,
                        item.Revision, item.Unit, remaining,
                        changedPackage.BomItemDeliveryOverrides.GetValueOrDefault(item.Id)?.Priority
                            ?? changedPackage.DrawingPriority,
                        changedPackage.BomItemDeliveryOverrides.GetValueOrDefault(item.Id)?.RequiredOn
                            ?? changedPackage.DrawingRequiredOn,
                        item.Material, item.SurfaceTreatment, item.HeatTreatment, item.SourceDocumentId)
                    {
                        MaterialCode = item.DrawingNumber,
                        SourceTrackingIds = [item.ReleaseTrackingId],
                        SourceVersionId = changedPackage.VersionBindings?.FirstOrDefault(binding =>
                            binding.DocumentId == item.SourceDocumentId)?.VersionId
                    }
                    : existing with { RequiredQuantity = existing.RequiredQuantity + remaining };
                var currentState = current.State with
                {
                    Lines = existing is null ? current.State.Lines.Append(transferred).ToArray()
                        : current.State.Lines.Select(line => line.Id == existing.Id ? transferred : line).ToArray(),
                    RevisionDecisions = current.State.RevisionDecisions.Append(decision).ToArray()
                };
                var currentUpdate = current with { State = currentState, RowVersion = current.RowVersion + 1 };
                if (await store.SaveTransferAsync(previousUpdate, previous.RowVersion,
                        currentUpdate, current.RowVersion, ct)) return previousUpdate;
            }
            previous = await store.FindAsync(oldReleasePackageId, ct)
                ?? throw new PdmNotFoundException("旧版生产记录不存在。");
            previous = await scanService.ApplyFlowAsync(previous, ct);
        }
        throw new PdmConflictException("图纸变更正在处理，请刷新后重试。");
    }

    private static ProductionTrackingState DisposeRevisionRemainder(ProductionTrackingState state, ProductionLot lot,
        ProductionRevisionDecision decision)
    {
        // 变更处置只指定批次总量。先抵扣各环节的暂停实物，再依流程顺序扣未暂停量，不抵扣已领用实物。
        var pools = ProductionQuantityFlow.Pools(state, lot);
        var remaining = decision.Quantity;
        var kind = decision.Action == "TransferNew" ? "Transferred" : "Cancelled";
        var held = Math.Min(remaining, pools.Sum(pool => pool.PausedQuantity));
        var available = remaining - held;
        foreach (var pool in pools)
        {
            var paused = Math.Min(held, pool.PausedQuantity);
            var active = Math.Min(available, pool.Quantity - pool.PausedQuantity);
            var quantity = paused + active;
            if (quantity == 0) continue;
            held -= paused;
            available -= active;
            remaining -= quantity;
            var movement = new ProductionMovement(Guid.NewGuid(), decision.RequestId, lot.Id, kind, quantity,
                decision.Actor, decision.DecidedAt, decision.Reason)
            {
                SourceKind = pool.Kind, FromStage = pool.Name, CancelledPauseQuantity = paused,
                FlowCredits = ProductionQuantityFlow.RemovalCredits(state, lot, pool.Kind, quantity)
            };
            state = state with { Movements = state.Movements.Append(movement).ToArray() };
        }
        if (remaining > 0) throw new PdmConflictException("各环节剩余实物数量不足，请刷新并核对已完成记录。");
        var updated = UpdateLotBalance(state, lot, true);
        return state with { Lots = state.Lots.Select(item => item.Id == lot.Id ? updated : item).ToArray() };
    }

    private static ProductionLot UpdateLotBalance(ProductionTrackingState state, ProductionLot lot, bool releaseSchedule)
    {
        var open = ProductionQuantityFlow.Outstanding(state, lot);
        var updated = lot with { Paused = open > 0 && ProductionQuantityFlow.Paused(state, lot) >= open };
        return releaseSchedule && open == 0
            ? updated with { Schedule = [], EstimatedHours = 0, PlannedOn = null, ResourceGroupId = null }
            : updated;
    }

    public async Task<ProductionTrackingRecord> RecordAsync(Guid id, RecordProductionMovement input,
        string actor, UserRole role, CancellationToken ct)
    {
        if (input.RequestId == Guid.Empty || input.Quantity <= 0) throw new PdmRuleException("请输入有效的操作编号和大于零的本次数量。");
        var current = await FindAsync(id, actor, role, ct);
        var control = ProductionDepartmentFlow.IsControl(input.Kind);
        if (control)
        {
            var permissions = await scanService.ControlPermissionsAsync(current.State.ProjectId, actor, ct);
            RequireFlowControl(permissions);
            if (ProductionScanService.RequiresAssignmentPermission(input.Kind)) RequireControlAssignment(permissions);
            if (input.Kind == "StageScrap" && !ProductionScanService.CanStageScrapProject(permissions))
                throw new UnauthorizedAccessException("环节报废仍需该项目的质量检验、采购页签查看和项目编辑权限。");
        }
        var originalLot = current.State.Lots.FirstOrDefault(item => item.Id == input.LotId)
            ?? throw new PdmNotFoundException("生产批次不存在，请重新扫码或刷新页面。");
        await ProductionDocumentGuard.RequireAsync(repository, current.State, originalLot.LineId, ct);
        U9UnitCatalog.RequireWholeQuantity(input.Quantity, current.State.Lines.Single(item => item.Id == originalLot.LineId).Unit, "本次数量");
        var labelCatalog = input.LabelPrinterId.HasValue ? await store.ScanCatalogAsync(current.State.CompanyId, ct) : null;
        var labelCompany = input.LabelPrinterId.HasValue
            ? (await repository.GetProjectNumberingOptionsAsync(ct)).Organizations.FirstOrDefault(item => item.Id == current.State.CompanyId)?.Name ?? "公司名称待补充"
            : string.Empty;
        if (input.LabelPrinterId.HasValue)
        {
            if (!await ProductionLabelService.CanManageProjectAsync(repository, current.State.ProjectId, actor, ct))
                throw new UnauthorizedAccessException("没有打印该项目包装标签的权限。");
            if (labelCatalog!.Printers.All(item => item.Id != input.LabelPrinterId || !item.IsActive))
                throw new PdmRuleException("请选择已启用的包装打印机。");
        }
        var dispositionPermission = ExternalInspectionDisposition.Permission(input.Kind);
        var basis = ExternalInspectionDisposition.Basis(input.Kind);
        if (dispositionPermission is not null)
        {
            if (TenantContext.CompanyId != current.State.CompanyId || !ExternalRework.Applies(current.State, originalLot)
                || !await AuthorizationPolicy.CanAsync(repository, current.State.ProjectId, actor, dispositionPermission, ct))
                throw new UnauthorizedAccessException("当前项目或批次不允许此项外协质检处置。");
            if (string.IsNullOrWhiteSpace(input.Note))
                throw new PdmRuleException("请填写让步接收或供应商退货原因。");
        }
        if (!ProductionFlowRules.Labels.ContainsKey(basis) && ProductionDepartmentFlow.Node(current.State, originalLot, input.Kind) is null)
            throw new PdmRuleException("生产操作类型无效，请刷新可办理步骤。");
        if (!control)
            await RequirePermissionAsync(actor, role, ProductionFlowRules.Permission(current.State, originalLot, basis), ct);
        // 即使整包已暂停、转线下或取消，也可以在权限核验后只读确认已入账的原请求。
        // 首次核对和并发重读用同一判断，只有当前版本确实没有该流水时才返回未受理标记。
        bool CheckReplay(ProductionTrackingState state)
        {
            if (state.ControlBatches.Any(item => item.RequestId == input.RequestId))
                throw new PdmConflictException("本次操作编号已用于整批生产控制，请通过原批量操作重试。");
            if (state.Movements.FirstOrDefault(item => item.RequestId == input.RequestId) is not { } movement)
            {
                if (!ProductionTrackingRules.IsActive(state)) throw new ProductionMovementInactiveException(state);
                return false;
            }
            if (movement.Actor != actor || movement.Kind != basis || movement.Disposition != (dispositionPermission is null ? null : input.Kind)
                || movement.LotId != input.LotId || movement.Quantity != input.Quantity
                || movement.Label?.PrinterId != input.LabelPrinterId
                || input.WorkstationId.HasValue && (movement.WorkstationId ?? Guid.Empty) != input.WorkstationId
                || input.SourceKind is not null && movement.SourceKind != input.SourceKind
                || (movement.Note ?? "") != (input.Note?.Trim() ?? "") || (movement.Recipient ?? "") != (input.Kind == "Issue" ? input.Recipient?.Trim() ?? "" : ""))
                throw new PdmConflictException("本次操作编号已用于其他内容，请刷新后重新确认。");
            return true;
        }
        if (CheckReplay(current.State)) return current;
        if (basis is "Pass" or "Rework" or "Scrap" && store is IProcessInspectionStore inspections
            && (await inspections.CatalogAsync(current.State.ProjectId, ct)).Templates.Any(x => x.Kind == "incoming"))
            throw new PdmRuleException("本项目已有来料检验模板，请在手机端「来料检验」中填写检查结果。");
        if ((originalLot.Frozen || originalLot.Paused) && !control) throw new PdmConflictException("该生产批次已暂停或因图纸变更冻结，请先处理后再操作。");
        if (ProductionTrackingRules.Total(current.State, originalLot.Id, "Transferred") + ProductionTrackingRules.Total(current.State, originalLot.Id, "Cancelled")
            + ProductionTrackingRules.Total(current.State, originalLot.Id, "TaskCancelled") >= originalLot.Quantity)
            throw new PdmConflictException("该批次剩余数量已转版或取消，不能继续登记旧版生产记录。");
        var actions = control ? ProductionScanService.ControlActions(current.State, [originalLot], [input.Kind])
            : (await scanService.ActionsAsync(current.State, actor, role, ct, includeControls: false)).Actions;
        var options = actions.Where(item => item.LotId == input.LotId && item.Kind == input.Kind
            && (!input.WorkstationId.HasValue || item.WorkstationId == input.WorkstationId)
            && (control && input.SourceKind is null || item.SourceKind == input.SourceKind)).ToArray();
        if (options.Length != 1) throw new PdmRuleException(options.Length == 0
            ? "当前账号、工位或前序环节不允许办理此步骤，请刷新可办理步骤后重新选择。" : "请选择本次办理的具体工位或异常发生环节。");
        var grant = options[0];
        if (input.LabelPrinterId.HasValue && (grant.Post != "Packing" || !ProductionLabelRules.IsPackaging(current.State, originalLot, input.Kind)))
            throw new PdmRuleException("只能随包装工序登记生成箱袋标签。");
        if (input.Quantity > grant.RemainingQuantity) throw new PdmRuleException("本次数量超过当前岗位和工位的可办理数量，请核对后重新确认。");
        if (input.Kind == "Resume" && grant.SourceKind is null && input.Quantity != grant.RemainingQuantity)
            throw new PdmRuleException("历史整批暂停请先全部恢复，再按环节和数量暂停。");
        var account = await repository.FindUserAsync(actor, ct);
        return await MutateAsync(id, actor, role,
            state => ApplyMovement(state, input with { Kind = basis }, grant, actor, role, account, labelCompany, labelCatalog,
                dispositionPermission is null ? null : input.Kind), ct, CheckReplay);
    }

    private ProductionTrackingState ApplyMovement(ProductionTrackingState state, RecordProductionMovement input,
        ProductionScanAction grant, string actor, UserRole role, UserAccount? account,
        string labelCompany = "", ProductionScanCatalog? labelCatalog = null, string? disposition = null)
    {
            var lot = state.Lots.FirstOrDefault(item => item.Id == input.LotId) ?? throw new PdmNotFoundException("生产批次不存在。");
            if (disposition is not null && !ExternalRework.Applies(state, lot))
                throw new PdmConflictException("批次已变更，不能办理外协质检处置。");
            var control = ProductionDepartmentFlow.IsControl(input.Kind);
            var pool = control && grant.SourceKind is not null
                ? ProductionQuantityFlow.Pools(state, lot).FirstOrDefault(item => item.Kind == grant.SourceKind) : null;
            var available = !control ? ProductionQuantityFlow.Remaining(state, lot, input.Kind, grant.ResourceGroup, grant.SourceKind)
                : pool is not null ? ProductionQuantityFlow.ControlRemaining(pool, input.Kind)
                : grant.SourceKind is null ? ProductionQuantityFlow.ControlRemaining(state, lot, input.Kind, null) : 0;
            if (ProductionFlowRules.Post(state, lot, input.Kind) != grant.Post || input.Quantity > available)
                throw new PdmConflictException("该批次环节或可办理数量已变化，请刷新后重新确认。");
            if (input.Kind == "Resume" && grant.SourceKind is null && input.Quantity != available)
                throw new PdmConflictException("历史整批暂停的剩余数量已变化，请刷新后再全部恢复。");
            if (input.Kind is "Rework" or "Scrap" && string.IsNullOrWhiteSpace(input.Note)) throw new PdmRuleException("返工或报废必须填写原因。");
            if (control && string.IsNullOrWhiteSpace(input.Note)) throw new PdmRuleException("暂停、恢复、取消或环节报废必须填写原因及实物处理说明。");
            if (input.Kind == "Issue" && string.IsNullOrWhiteSpace(input.Recipient)) throw new PdmRuleException("领料时必须填写实际领料人。");
            var source = grant.SourceKind;
            if (input.Kind == "Scrap" && source is null)
            {
                var steps = ProductionQuantityFlow.Steps(state, lot);
                var index = Array.IndexOf(steps, "Pass");
                source = index > 0 ? steps[index - 1] : "Assigned";
            }
            var movement = new ProductionMovement(Guid.NewGuid(), input.RequestId, lot.Id, input.Kind, input.Quantity,
                actor, clock.GetUtcNow(), input.Note?.Trim(), input.Kind == "Issue" ? input.Recipient?.Trim() : null)
            {
                ActorName = string.IsNullOrWhiteSpace(account?.DisplayName) ? "姓名待补充" : account.DisplayName, ActorRoles = string.Join(",", account?.EffectiveRoleCodes ?? [role.ToString()]),
                BindingId = grant.BindingId == Guid.Empty ? null : grant.BindingId, Post = grant.Post, WorkstationId = grant.WorkstationId == Guid.Empty ? null : grant.WorkstationId,
                WorkstationName = grant.WorkstationId == Guid.Empty ? null : grant.WorkstationName, ResourceGroup = grant.Post is "Machining" or "Trace" ? grant.ResourceGroup : null,
                FromStage = grant.SourceName ?? ProductionFlowRules.Stage(state, lot), OperationName = grant.Label, SourceKind = source, Disposition = disposition,
                CancelledPauseQuantity = input.Kind is "Cancelled" or "TaskCancelled" ? Math.Min(input.Quantity, pool?.PausedQuantity ?? 0) : 0,
                FlowCredits = ProductionQuantityFlow.IsRemoval(input.Kind) && source is not null
                    ? ProductionQuantityFlow.RemovalCredits(state, lot, source, input.Quantity) : []
            };
            if (input.LabelPrinterId is Guid printerId)
            {
                var line = state.Lines.Single(item => item.Id == lot.LineId);
                var label = new ProductionLabelSnapshot(movement.Id, lot.Id, line.Id, printerId,
                    labelCompany, state.ProjectCode, line.Name, line.DrawingNumber,
                    line.DisplayRevision ?? line.Revision, state.PackageNumber, input.Quantity, line.Unit,
                    movement.OccurredAt, labelCatalog!.LabelWidthMm, labelCatalog.LabelHeightMm,
                    $"UPLM-PACK|{state.ReleasePackageId:N}|{movement.Id:N}");
                movement = movement with { Label = label };
                state = state with { PrintJobs = state.PrintJobs.Append(new(Guid.NewGuid(), label.Id, printerId,
                    input.RequestId, actor, movement.OccurredAt)).ToArray() };
            }
            var after = state with { Movements = state.Movements.Append(movement).ToArray() };
            var changedLot = UpdateLotBalance(after, lot, input.Kind is "Cancelled" or "TaskCancelled");
            after = after with { Lots = state.Lots.Select(item => item.Id == lot.Id ? changedLot : item).ToArray() };
            movement = movement with { ToStage = ProductionFlowRules.Stage(after, changedLot) };
            return after with { Movements = state.Movements.Append(movement).ToArray() };
    }

    private static void RequireFlowControl(IReadOnlySet<string> permissions)
    {
        if (!ProductionScanService.CanControlProject(permissions))
            throw new UnauthorizedAccessException(ProductionScanService.FlowControlDenied);
    }

    private static void RequireControlAssignment(IReadOnlySet<string> permissions)
    {
        if (!permissions.Contains(PermissionCodes.ProductionAssign))
            throw new UnauthorizedAccessException(ProductionScanService.ControlCancellationDenied);
    }

    public async Task<ProductionScanContext> BatchControlActionsAsync(Guid id, string actor, UserRole role, CancellationToken ct)
    {
        var current = await FindAsync(id, actor, role, ct);
        var permissions = await scanService.ControlPermissionsAsync(current.State.ProjectId, actor, ct);
        if (!ProductionScanService.CanControlProject(permissions)) return new([], ProductionScanService.FlowControlDenied);
        if (!ProductionTrackingRules.IsActive(current.State)) return new([], ProductionTrackingRules.InactiveHint(current.State));
        var canCancel = permissions.Contains(PermissionCodes.ProductionAssign);
        var kinds = canCancel ? ProductionFlowRules.BatchControlKinds
            : ProductionFlowRules.BatchControlKinds.Where(kind => !ProductionScanService.RequiresAssignmentPermission(kind)).ToArray();
        var actions = ProductionScanService.ControlActions(current.State, current.State.Lots, kinds).ToArray();
        return new(actions, "") { CanControl = true, CanCancelUnassignedDemand = canCancel,
            ControlCancellationHint = canCancel ? null : ProductionScanService.ControlCancellationDenied };
    }

    public async Task<ProductionTrackingRecord> BatchControlsAsync(Guid id, BatchProductionControl input,
        string actor, UserRole role, CancellationToken ct)
    {
        if (input.ExpectedRowVersion is null)
            throw new PdmRuleException("缺少生产记录版本，请刷新后重新批量办理。");
        if (input.RequestId == Guid.Empty || !ProductionFlowRules.BatchControlKinds.Contains(input.Kind)
            || input.Items is null || input.Items.Count == 0 || input.Items.Any(item => item is null || item.LotId == Guid.Empty || item.Quantity <= 0))
            throw new PdmRuleException("请选择暂停、恢复、取消任务或取消需求，并填写有效批次及大于零的数量。");
        if (string.IsNullOrWhiteSpace(input.Reason))
            throw new PdmRuleException("批量暂停、恢复或取消必须填写原因及实物处理说明。");
        if (input.Items.GroupBy(item => (item.LotId, item.SourceKind)).Any(group => group.Count() > 1))
            throw new PdmRuleException("同一批次的同一环节不能重复选择，请合并数量后重试。");
        var items = input.Items.OrderBy(item => item.LotId).ThenBy(item => item.SourceKind, StringComparer.Ordinal).ToArray();
        var current = await FindAsync(id, actor, role, ct);
        var permissions = await scanService.ControlPermissionsAsync(current.State.ProjectId, actor, ct);
        RequireFlowControl(permissions);
        if (ProductionScanService.RequiresAssignmentPermission(input.Kind)) RequireControlAssignment(permissions);
        ProductionTrackingRules.RequireActive(current.State);
        var lots = current.State.Lots.ToDictionary(item => item.Id);
        var selectedLots = items.Select(item => lots.GetValueOrDefault(item.LotId)
            ?? throw new PdmNotFoundException("所选生产批次不属于当前发布包，请刷新后重新选择。")).DistinctBy(lot => lot.Id).ToArray();
        bool Replay(ProductionTrackingRecord record)
        {
            var existing = record.State.ControlBatches.FirstOrDefault(batch => batch.RequestId == input.RequestId);
            if (existing is null) return false;
            if (existing.Actor != actor || existing.Kind != input.Kind || existing.Reason != input.Reason.Trim()
                || !existing.Items.SequenceEqual(items))
                throw new PdmConflictException("本次批量操作编号已用于其他内容，请刷新后重新确认。");
            return true;
        }
        // 重试仍使用当前权限；已完成回执不受旧 expectedRowVersion 或已消耗数量影响。
        if (Replay(current)) return current;
        if (current.State.Movements.Any(item => item.RequestId == input.RequestId)
            || current.State.DemandCancellations.Any(item => item.RequestId == input.RequestId))
            throw new PdmConflictException("本次操作编号已用于其他生产记录，请重新确认。");
        if (current.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("生产记录已被其他人员修改，请刷新后重新批量办理。");
        var lines = current.State.Lines.ToDictionary(item => item.Id);
        var byLot = items.ToLookup(item => item.LotId);
        var account = await repository.FindUserAsync(actor, ct);
        var movements = new List<ProductionMovement>(items.Length);
        foreach (var (lot, scoped) in ProductionScanService.ControlLotStates(current.State, selectedLots))
        {
            ct.ThrowIfCancellationRequested();
            var actions = ProductionScanService.ControlActions(scoped, scoped.Lots, [input.Kind]).ToLookup(a => a.SourceKind);
            var line = lines[lot.LineId];
            var changed = scoped;
            foreach (var item in byLot[lot.Id])
            {
                U9UnitCatalog.RequireWholeQuantity(item.Quantity, line.Unit, "本次数量");
                var grant = actions[item.SourceKind].SingleOrDefault()
                    ?? throw new PdmRuleException($"{line.DrawingNumber} 的所选环节当前不可办理，请刷新后重新选择。");
                if (item.Quantity > grant.RemainingQuantity)
                    throw new PdmRuleException($"{line.DrawingNumber} 的本次数量超过当前环节可办理数量，请核对后重新确认。");
                if (input.Kind == "Resume" && grant.SourceKind is null && item.Quantity != grant.RemainingQuantity)
                    throw new PdmRuleException("历史整批暂停请先全部恢复，再按环节和数量暂停。");
                changed = ApplyMovement(changed, new(item.LotId, input.Kind, item.Quantity, input.RequestId,
                    input.Reason, SourceKind: item.SourceKind), grant, actor, role, account);
            }
            lots[lot.Id] = changed.Lots[0];
            movements.AddRange(changed.Movements.Skip(scoped.Movements.Count));
        }
        var updated = current.State with
        {
            Lots = current.State.Lots.Select(lot => lots[lot.Id]).ToArray(),
            Movements = [.. current.State.Movements, .. movements]
        };
        // 每条物料在提交前核对一次图档；所有控制及回执作为同一 JSON 状态执行一次 CAS。
        foreach (var lineId in selectedLots.Select(lot => lot.LineId).Distinct())
            await ProductionDocumentGuard.RequireAsync(repository, updated, lineId, ct);
        updated = updated with { ControlBatches = updated.ControlBatches.Append(new(input.RequestId, input.Kind,
            items, input.Reason.Trim(), actor, clock.GetUtcNow())).ToArray() };
        var candidate = current with { State = updated, RowVersion = current.RowVersion + 1 };
        ct.ThrowIfCancellationRequested();
        if (await store.SaveAsync(candidate, current.RowVersion, ct)) return candidate;
        var latest = await store.FindAsync(id, ct) ?? throw new PdmNotFoundException("发布跟踪单不存在。");
        if (Replay(latest)) return await scanService.ApplyFlowAsync(latest, ct);
        throw new PdmConflictException("生产记录已被其他人员修改，整批未提交，请刷新后重新确认。");
    }

    public async Task<ProductionTrackingRecord> ScheduleAsync(Guid id, ProductionScheduleInput input,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionSchedule, ct);
        if (input.RequestId == Guid.Empty || input.Slots.Count == 0 || input.Slots.Any(slot =>
                string.IsNullOrWhiteSpace(slot.ResourceGroupId) || slot.Hours <= 0))
            throw new PdmRuleException("请选择资源组、日期和大于零的预计工时。");
        var current = await FindAsync(id, actor, role, ct);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            ProductionTrackingRules.RequireActive(current.State);
            if (current.State.Movements.Any(item => item.RequestId == input.RequestId)) return current;
            if (current.State.Scope == ReleaseScope.NonStandardLongLead && current.State.FormalReleasePackageId is null)
                throw new PdmRuleException("请先完成正式图纸发布，再确认生产排程。");
            var lot = current.State.Lots.FirstOrDefault(item => item.Id == input.LotId)
                ?? throw new PdmNotFoundException("生产批次不存在。");
            if (lot.Route != "Self") throw new PdmRuleException("内部资源排产只适用于自制批次。");
            if (ProductionQuantityFlow.Outstanding(current.State, lot) <= 0)
                throw new PdmConflictException("该批次已无剩余生产数量，不能重新排产。");
            if (lot.Schedule.Count == 0 && ProductionFlowRules.Received(current.State, lot) <= 0)
                throw new PdmRuleException("该批次尚未由生产岗位扫码签收，请先完成生产签收。");
            var oldGroups = ProductionFlowRules.ResourceGroups(lot).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (oldGroups.Count > 0 && ProductionFlowRules.ActiveMovements(current.State, lot.Id).Any(item => item.Kind == "Start")
                && !oldGroups.SetEquals(input.Slots.Select(slot => slot.ResourceGroupId)))
                throw new PdmRuleException("该批次已扫码开工，不能增加或移除机加工序资源组；可调整原资源组的日期和工时。");
            var startedGroups = current.State.Movements.Where(item => item.LotId == lot.Id && item.Kind == "Start" && !string.IsNullOrEmpty(item.ResourceGroup))
                .Select(item => item.ResourceGroup!).Distinct(StringComparer.OrdinalIgnoreCase);
            if (startedGroups.Any(group => !input.Slots.Any(slot => slot.ResourceGroupId.Equals(group, StringComparison.OrdinalIgnoreCase))))
                throw new PdmRuleException("已扫码开工的资源组不能从排程中移除，请保留原工序。");
            if (lot.Frozen || lot.Paused) throw new PdmConflictException("该批次已冻结或暂停，不能确认排产。");
            if (lot.Schedule.Count > 0 && string.IsNullOrWhiteSpace(input.ChangeReason))
                throw new PdmRuleException("调整已确认的排程时必须填写原因。");
            if (input.PromisedOn < input.Slots.Max(slot => slot.Date))
                throw new PdmRuleException("预计完成日期不能早于最后一个排产日期。");
            var updatedLot = lot with
            {
                Schedule = input.Slots.ToArray(), ResourceGroupId = input.Slots[0].ResourceGroupId,
                PlannedOn = input.Slots.Min(slot => slot.Date),
                EstimatedHours = input.Slots.Sum(slot => slot.Hours), PromisedOn = input.PromisedOn
            };
            var state = current.State with
            {
                Lots = current.State.Lots.Select(item => item.Id == lot.Id ? updatedLot : item).ToArray(),
                Movements = current.State.Movements.Append(new ProductionMovement(Guid.NewGuid(), input.RequestId,
                    lot.Id, "Scheduled", lot.Quantity, actor, clock.GetUtcNow(),
                    $"{input.Slots.Count} 天；预计 {input.Slots.Sum(slot => slot.Hours)} 小时。{input.ChangeReason?.Trim()}")).ToArray()
            };
            var candidate = current with { State = state, RowVersion = current.RowVersion + 1 };
            if (await store.SaveScheduleAsync(candidate, current.RowVersion, ct)) return candidate;
            current = await store.FindAsync(id, ct) ?? throw new PdmNotFoundException("发布跟踪单不存在。");
            current = await scanService.ApplyFlowAsync(current, ct);
        }
        throw new PdmConflictException("排产正被其他人员调整，请刷新后重试。");
    }

    public async Task<(ProductionCapacityState Calendar, IReadOnlyList<ProductionCapacityUsage> Usage)> CapacityAsync(
        string actor, UserRole role, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductionCapacityManage, ct))
            await RequirePermissionAsync(actor, role, ProductionCenterPermissions.CapacityView, ct);
        var companyId = TenantContext.CompanyId ?? throw new UnauthorizedAccessException("当前公司信息无效。");
        var calendar = await store.CapacityAsync(companyId, ct);
        var reservations = (await store.ListCompanyAsync(companyId, ct))
            .Where(record => !ProductionTrackingRules.IsTerminal(record.State))
            .SelectMany(record => record.State.Lots.Where(lot => lot.Route == "Self"))
            .SelectMany(lot => lot.Schedule)
            .GroupBy(slot => (slot.ResourceGroupId, slot.Date))
            .ToDictionary(group => group.Key, group => group.Sum(slot => slot.Hours));
        var usage = calendar.Days.Select(day => new ProductionCapacityUsage(day.ResourceGroupId, day.Date,
            day.AvailableHours, reservations.GetValueOrDefault((day.ResourceGroupId, day.Date)))).ToArray();
        return (calendar, usage);
    }

    public async Task<ProductionCapacityState> SetCapacityAsync(ProductionCapacityInput input,
        string actor, UserRole role, CancellationToken ct)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ProductionCapacityManage, ct);
        if (string.IsNullOrWhiteSpace(input.ResourceGroupId) || input.AvailableHours < 0 || input.AvailableHours > 1000)
            throw new PdmRuleException("请填写资源组及当天有效的可用工时。");
        var companyId = TenantContext.CompanyId ?? throw new UnauthorizedAccessException("当前公司信息无效。");
        var current = await store.CapacityAsync(companyId, ct);
        if (current.RowVersion != input.ExpectedRowVersion)
            throw new PdmConflictException("资源日历已被其他人员修改，请刷新后重试。");
        var days = current.Days.Where(item => item.ResourceGroupId != input.ResourceGroupId.Trim()
                || item.Date != input.Date)
            .Append(new ProductionCapacityDay(input.ResourceGroupId.Trim(), input.Date, input.AvailableHours)).ToArray();
        var updated = current with { Days = days, RowVersion = current.RowVersion + 1 };
        if (!await store.SaveCapacityAsync(updated, current.RowVersion, ct))
            throw new PdmConflictException("资源日历已被其他人员修改，请刷新后重试。");
        return updated;
    }

    public async Task<IReadOnlyList<ProductionScanResult>> ResolveScanAsync(string code,
        string actor, UserRole role, CancellationToken ct)
    {
        var seeds = await ResolveScanCoreAsync(code, actor, role, ct);
        var boundBatch = PdfReleaseIdentity.TryDecodeBatch(code, out _, out _, out _, out _);
        var results = new List<ProductionScanResult>();
        ProductionTrackingState? inactive = null;
        var projects = new Dictionary<Guid, IReadOnlyList<ProductionTrackingState>>();
        foreach (var group in seeds.GroupBy(item => item.ReleasePackageId))
        {
            var package = await repository.FindReleasePackageAsync(group.Key, ct)
                ?? throw new PdmNotFoundException("扫码对应的发布记录不存在。");
            if (!projects.TryGetValue(package.ProjectId, out var records))
                projects[package.ProjectId] = records = await ScanRecordsAsync(package.ProjectId, ct);
            var state = records.FirstOrDefault(item => item.ReleasePackageId == group.Key);
            if (state is null) continue;
            if (!ProductionTrackingRules.IsActive(state))
            {
                inactive ??= state;
                continue;
            }
            foreach (var seed in group)
            {
                var line = state.Lines.Single(item => item.Id == seed.LineId);
                if (seed.LotId.HasValue)
                    results.Add(ScanResult(state, line, state.Lots.Single(item => item.Id == seed.LotId)));
                else if (boundBatch)
                    results.Add(ScanResult(state, line));
                else
                    results.AddRange(records.Where(ProductionTrackingRules.IsActive).SelectMany(record => record.Lines.Where(item => SameScanDemand(line, item))
                        .Select(item => ScanResult(record, item))));
            }
        }
        if (results.Count == 0 && inactive is not null) ProductionTrackingRules.RequireActive(inactive);
        return results.DistinctBy(item => (item.ReleasePackageId, item.LineId, item.LotId)).ToArray();
    }

    public async Task<ProductionScanContext> ActionsAsync(Guid id, string actor, UserRole role, CancellationToken ct, bool sharedRelease = false)
    {
        var record = await ReadReleaseAsync(id, actor, role, sharedRelease ? ReleaseReadAccess.StatusOrOperation : ReleaseReadAccess.ProjectContent, ct);
        var context = await scanService.ActionsAsync(record.State, actor, role, ct);
        if (!ProductionTrackingRules.IsActive(record.State)) return context;
        var others = (await ScanRecordsAsync(record.State.ProjectId, ct)).Where(state => state.ReleasePackageId != id
            && ProductionTrackingRules.IsActive(state)).ToArray();
        return context with { RelatedDemands = record.State.Lines.SelectMany(line => others.SelectMany(state =>
            state.Lines.Where(other => SameScanDemand(line, other) && ProductionTrackingRules.EffectiveDemand(state, other) > 0)
                .Select(other => ScanResult(state, other) with { RelatedToLineId = line.Id }))).ToArray() };
    }

    private async Task<IReadOnlyList<ProductionTrackingState>> ScanRecordsAsync(Guid projectId, CancellationToken ct)
    {
        var published = (await repository.ListReleasePackagesAsync(projectId, ct))
            .Where(package => package.State == ReleasePackageState.Published && TrackedScope(package.Scope)).Select(package => package.Id).ToHashSet();
        var records = (await store.ListProjectAsync(projectId, ct)).Where(record => published.Contains(record.State.ReleasePackageId)).ToArray();
        if (records.Length == 0) return [];
        var catalog = await store.ScanCatalogAsync(records[0].State.CompanyId, ct);
        return records.Select(record => ProductionDepartmentFlow.ApplyCatalog(record.State, catalog)).OrderBy(state => state.PublishedAt).ToArray();
    }

    private static bool SameScanDemand(ProductionLine left, ProductionLine right) => left.Revision == right.Revision
        && (left.SourceTrackingIds.Intersect(right.SourceTrackingIds).Any()
            || string.Equals(left.MaterialKey, right.MaterialKey, StringComparison.OrdinalIgnoreCase));

    private static ProductionScanResult ScanResult(ProductionTrackingState state, ProductionLine line, ProductionLot? lot = null) =>
        new(state.ReleasePackageId, line.Id, lot?.Id, state.PackageNumber, line.DrawingNumber, line.Name, line.Revision,
            ProductionTrackingRules.Status(state))
        {
            RequiredQuantity = ProductionTrackingRules.EffectiveDemand(state, line), UnassignedQuantity = ProductionTrackingRules.Unassigned(state, line),
            LotQuantity = lot?.Quantity, Unit = line.Unit, IsSupplement = state.Scope == ReleaseScope.NonStandardSupplement
        };

    private async Task<IReadOnlyList<ProductionScanResult>> ResolveScanCoreAsync(string code,
        string actor, UserRole role, CancellationToken ct)
    {
        code = code.Trim();
        if (PdfReleaseIdentity.TryDecodeBatch(code, out var batchModel, out var batchRevision, out var batchId, out var deliveryId))
        {
            var batch = await repository.FindReleasePackageAsync(batchId, ct);
            if (batch is not null && ReleasePreviewPolicy.DeliversFrozenDrawings(batch))
                return await ResolveFrozenDeliveryScanAsync(batch, batchModel, batchRevision, actor, role, ct, deliveryId);
            return (await ResolveDisplayScanAsync(batchModel, batchRevision, actor, role, ct, batchId, deliveryId))
                .Where(item => item.ReleasePackageId == batchId).ToArray();
        }
        if (PdfReleaseIdentity.TryDecodeDisplay(code, out var model, out var revision))
            return await ResolveDisplayScanAsync(model, revision, actor, role, ct);
        if (code.Trim().StartsWith("UPLM-PDF|", StringComparison.Ordinal))
            return await ResolvePdfScanAsync(code, actor, role, ct);
        var parts = code.Trim().Split('|');
        if (parts.Length == 3 && parts[0] == "UPLM-PACK"
            && Guid.TryParse(parts[1], out var labelReleaseId) && Guid.TryParse(parts[2], out var labelId))
        {
            var record = await FindAsync(labelReleaseId, actor, role, ct);
            var label = record.State.Movements.Select(item => item.Label).FirstOrDefault(item => item?.Id == labelId)
                ?? throw new PdmNotFoundException("包装标签不存在，请核对标签。");
            await ProductionDocumentGuard.RequireAsync(repository, record.State, label.LineId, ct);
            return [ScanResult(record.State, record.State.Lines.Single(item => item.Id == label.LineId),
                record.State.Lots.Single(item => item.Id == label.LotId))];
        }
        if (parts.Length == 3 && parts[0] == "UPLM-PRODUCTION"
            && Guid.TryParse(parts[1], out var packageId) && Guid.TryParse(parts[2], out var lotId))
        {
            var record = await FindAsync(packageId, actor, role, ct);
            var lot = record.State.Lots.FirstOrDefault(item => item.Id == lotId)
                ?? throw new PdmNotFoundException("批次二维码已失效，请刷新生产任务。");
            var line = record.State.Lines.Single(item => item.Id == lot.LineId);
            await ProductionDocumentGuard.RequireAsync(repository, record.State, line.Id, ct);
            return [new(packageId, line.Id, lot.Id, record.State.PackageNumber,
                line.DrawingNumber, line.Name, line.Revision, ProductionTrackingRules.Status(record.State))];
        }
        if (parts.Length == 1 && code.Trim().Length is > 0 and <= 100 && !code.Contains('\n') && !code.Contains('\r'))
            return await ResolveNameplateScanAsync(code.Trim(), actor, role, ct);
        if (parts.Length != 4 || parts[0] != "UPLM-DRAWING" || !Guid.TryParse(parts[3], out var drawingId))
            throw new PdmRuleException("二维码格式不正确，请扫描正式图纸、铭牌序列号二维码或生产批次流转卡。");
        var drawing = await repository.FindDocumentAsync(drawingId, ct)
            ?? throw new PdmNotFoundException("图纸不存在，请重新扫码。");
        await RequireProjectAsync(drawing.ProjectId, actor, role, ct);
        var formal = (await drawings.ListAsync(actor, role, true, drawing.ProjectId, ct))
            .Where(item => !item.MaterialCopyBomItemId.HasValue && item.DocumentId == drawingId && item.Revision == parts[2]
                && string.Equals(item.Model, Uri.UnescapeDataString(parts[1]), StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var records = await EnsureProjectAsync((await repository.FindProjectAsync(drawing.ProjectId, ct))!, ct);
        return records.SelectMany(record => record.State.Lines.Select(line => (record, line)))
            .Where(entry => formal.Any(item =>
                (item.ReleasePackageId == entry.record.State.ReleasePackageId
                    || item.ReleasePackageId == entry.record.State.FormalReleasePackageId) &&
                item.BomItems.Any(bom =>
                entry.line.SourceBomItemIds.Contains(bom.Id) ||
                BomReleaseAggregation.MaterialKey(bom) == entry.line.MaterialKey)))
            .Select(entry => new ProductionScanResult(entry.record.State.ReleasePackageId, entry.line.Id, null,
                entry.record.State.PackageNumber, entry.line.DrawingNumber, entry.line.Name,
                entry.line.Revision, ProductionTrackingRules.Status(entry.record.State))).ToArray();
    }

    private async Task<IReadOnlyList<ProductionScanResult>> ResolveNameplateScanAsync(string serialNumber,
        string actor, UserRole role, CancellationToken ct)
    {
        var results = new List<ProductionScanResult>();
        foreach (var candidate in await store.FindNameplateSerialAsync(serialNumber, TenantContext.CompanyId, ct))
        {
            var package = await repository.FindReleasePackageAsync(candidate.State.ReleasePackageId, ct);
            if (package?.State != ReleasePackageState.Published || package.Scope != ReleaseScope.Nameplate
                || !package.NonStandardBomSnapshot.Any(item => item.NameplateContent?.SerialNumber == serialNumber)) continue;
            var record = await FindAsync(package.Id, actor, role, ct);
            results.AddRange(record.State.Lines.Where(line => line.NameplateContent?.SerialNumber == serialNumber)
                .Select(line => ScanResult(record.State, line)));
        }
        return results;
    }

    private async Task<IReadOnlyList<ProductionScanResult>> ResolveDisplayScanAsync(string model, string revision,
        string actor, UserRole role, CancellationToken ct, Guid? exactPackageId = null, Guid? deliveryId = null)
    {
        var results = new List<ProductionScanResult>();
        var packages = new Dictionary<Guid, ReleasePackage>();
        foreach (var drawing in (await drawings.ListIndexAsync(actor, role, true, ct))
            .Where(item => item.Revision == revision && item.MatchesDelivery(exactPackageId, deliveryId)
                && (!deliveryId.HasValue || item.DeliveryId != item.DocumentId)))
        {
            var formal = await repository.FindDocumentVersionAsync(drawing.DocumentId, drawing.VersionId, ct);
            if (formal is null) continue;
            if (!packages.TryGetValue(drawing.ReleasePackageId, out var package))
            {
                package = await repository.FindReleasePackageAsync(drawing.ReleasePackageId, ct)
                    ?? throw new PdmNotFoundException("二维码对应的发布记录不存在。");
                packages[package.Id] = package;
            }
            if (!MaterialCopyDelivery.DeliveryIds(package, drawing.DocumentId).Contains(drawing.DeliveryId)) continue;
            package = MaterialCopyDelivery.ForDelivery(package, drawing.DeliveryId);
            if (formal.SourceVersionId is null)
            {
                var legacyModels = ReleaseBoundSourceReader.ModelDocumentIds(package, drawing.DocumentId, formal.ReferenceSnapshot).ToHashSet();
                if (legacyModels.Count == 0) legacyModels.UnionWith((await repository.ListDocumentRelationsAsync(package.ProjectId, ct))
                    .Where(item => item.DrawingDocumentId == drawing.DocumentId).Select(item => item.ModelDocumentId));
                if (!string.Equals(ReleaseBoundSourceReader.DrawingModel(package, formal, legacyModels, drawing.DrawingNumber), model,
                    StringComparison.OrdinalIgnoreCase)) continue;
                await drawings.EnsureProductionUseAllowedAsync(drawing.DocumentId, formal.Id, ct);
                var project = await RequireProjectAsync(drawing.ProjectId, actor, role, ct);
                var frozenBom = ProductionDrawingQuantities.FrozenItems(package);
                var legacyBom = frozenBom.Where(item => item.SourceDocumentId.HasValue && legacyModels.Contains(item.SourceDocumentId.Value)).ToArray();
                if (legacyBom.Length == 0) legacyBom = frozenBom.Where(item => string.Equals(item.DrawingNumber, drawing.DrawingNumber, StringComparison.OrdinalIgnoreCase)).ToArray();
                legacyBom = MaterialCopyDelivery.ForModel(package, legacyBom);
                foreach (var record in (await EnsureProjectAsync(project, ct)).Where(record => record.State.ReleasePackageId == package.Id
                    || record.State.FormalReleasePackageId == package.Id))
                foreach (var line in record.State.Lines.Where(line => legacyBom.Any(item => line.SourceBomItemIds.Contains(item.Id)
                    || line.MaterialKey == BomReleaseAggregation.MaterialKey(item))))
                    results.Add(new(record.State.ReleasePackageId, line.Id, null, record.State.PackageNumber,
                        line.DrawingNumber, line.Name, line.Revision, ProductionTrackingRules.Status(record.State)));
                continue;
            }
            var binding = package.VersionBindings?.FirstOrDefault(item => item.DocumentId == drawing.DocumentId);
            if (binding is null) continue;
            var source = await repository.FindDocumentVersionAsync(binding.DocumentId, binding.VersionId, ct);
            if (source is null) continue;
            var models = ReleaseBoundSourceReader.ModelDocumentIds(package, binding.DocumentId, source.ReferenceSnapshot).ToHashSet();
            if (models.Count == 0) models.UnionWith((await repository.ListDocumentRelationsAsync(package.ProjectId, ct))
                .Where(item => item.DrawingDocumentId == drawing.DocumentId).Select(item => item.ModelDocumentId));
            if (!string.Equals(ReleaseBoundSourceReader.DrawingModel(package, source, models, drawing.DrawingNumber), model,
                StringComparison.OrdinalIgnoreCase)) continue;
            results.AddRange(await ResolvePdfScanAsync(PdfReleaseIdentity.Encode(package.Id, binding.VersionId), actor, role, ct, deliveryId));
        }
        return results.DistinctBy(item => (item.ReleasePackageId, item.LineId, item.LotId)).ToArray();
    }

    private async Task<IReadOnlyList<ProductionScanResult>> ResolveFrozenDeliveryScanAsync(ReleasePackage package,
        string model, string revision, string actor, UserRole role, CancellationToken ct, Guid? deliveryId)
    {
        if (package.State != ReleasePackageState.Published) return [];
        await RequireProjectAsync(package.ProjectId, actor, role, ct);
        var results = new List<ProductionScanResult>();
        foreach (var item in package.DrawingReview?.Items ?? [])
        {
            if (deliveryId is Guid key && (key == item.DocumentId || !MaterialCopyDelivery.DeliveryIds(package, item.DocumentId).Contains(key))) continue;
            var delivery = MaterialCopyDelivery.ForDelivery(package, deliveryId ?? item.DocumentId);
            if (!delivery.PdfDeliveryArtifacts.TryGetValue(item.DocumentId, out var preview)
                || preview.Format != DocumentPreviewFormat.Pdf || !string.Equals(preview.SourceSha256, item.Sha256, StringComparison.OrdinalIgnoreCase))
                continue;
            var drawing = await repository.FindDocumentAsync(item.DocumentId, ct);
            if (drawing?.ProjectId != package.ProjectId || drawing.Kind != DocumentKind.Drawing || drawing.State == DocumentLifecycleState.Obsolete)
                continue;
            var version = await repository.FindDocumentVersionAsync(item.DocumentId, item.VersionId, ct);
            if (version is null || version.Sha256 != item.Sha256 || version.Revision.Display != revision) continue;
            var modelIds = ReleaseBoundSourceReader.ModelDocumentIds(package, item.DocumentId, version.ReferenceSnapshot);
            if (!string.Equals(ReleaseBoundSourceReader.DrawingModel(delivery, version, modelIds, drawing.DrawingNumber), model,
                StringComparison.OrdinalIgnoreCase)) continue;
            results.AddRange((await ResolvePdfScanAsync(PdfReleaseIdentity.Encode(package.Id, item.VersionId), actor, role, ct, deliveryId))
                .Where(result => result.ReleasePackageId == package.Id));
        }
        return results.DistinctBy(result => result.LineId).ToArray();
    }

    private async Task<IReadOnlyList<ProductionScanResult>> ResolvePdfScanAsync(string code, string actor, UserRole role, CancellationToken ct,
        Guid? deliveryId = null)
    {
        if (!PdfReleaseIdentity.TryDecode(code, out var packageId, out var sourceId))
            throw new PdmRuleException("PDF二维码格式不正确，请扫描正式生产图纸。");
        var package = await repository.FindReleasePackageAsync(packageId, ct)
            ?? throw new PdmNotFoundException("二维码对应的发布记录不存在，请核对图纸来源。");
        await RequireProjectAsync(package.ProjectId, actor, role, ct);
        if (package.State != ReleasePackageState.Published) throw new PdmRuleException("二维码对应的图纸尚未正式发布，请核对后使用。");
        var binding = package.VersionBindings?.SingleOrDefault(item => item.VersionId == sourceId)
            ?? throw new PdmRuleException("二维码来源不在该发布包的冻结清单中，请核对图纸。");
        if (deliveryId is Guid key && (key == binding.DocumentId || !MaterialCopyDelivery.DeliveryIds(package, binding.DocumentId).Contains(key))) return [];
        package = MaterialCopyDelivery.ForDelivery(package, deliveryId ?? binding.DocumentId);
        var drawing = await repository.FindDocumentAsync(binding.DocumentId, ct)
            ?? throw new PdmNotFoundException("二维码对应的图纸不存在。");
        if (drawing.ProjectId != package.ProjectId || drawing.Kind != DocumentKind.Drawing || drawing.State == DocumentLifecycleState.Obsolete)
            throw new PdmRuleException("二维码对应的图纸已失效，请核对生产图纸。");
        var source = await repository.FindDocumentVersionAsync(binding.DocumentId, sourceId, ct);
        if (source is null || !string.Equals(source.Sha256, binding.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("二维码对应的冻结来源校验失败，请联系项目负责人核对。");
        var models = ReleaseBoundSourceReader.ModelDocumentIds(package, binding.DocumentId, source.ReferenceSnapshot).ToHashSet();
        if (models.Count == 0) models.UnionWith((await repository.ListDocumentRelationsAsync(package.ProjectId, ct))
            .Where(relation => relation.DrawingDocumentId == drawing.Id).Select(relation => relation.ModelDocumentId));
        var bom = MaterialCopyDelivery.ForModel(package, ProductionDrawingQuantities.FrozenItems(package)
            .Where(item => item.SourceDocumentId.HasValue && models.Contains(item.SourceDocumentId.Value)));
        var records = await EnsureProjectAsync((await repository.FindProjectAsync(package.ProjectId, ct))!, ct);
        return records.SelectMany(record => record.State.Lines.Select(line => (record, line)))
            .Where(entry => bom.Any(item => entry.line.Revision == item.Revision
                && (entry.line.SourceTrackingIds.Contains(item.ReleaseTrackingId) || entry.line.SourceBomItemIds.Contains(item.Id)
                    || entry.line.MaterialKey == BomReleaseAggregation.MaterialKey(item))))
            .Select(entry => new ProductionScanResult(entry.record.State.ReleasePackageId, entry.line.Id, null,
                entry.record.State.PackageNumber, entry.line.DrawingNumber, entry.line.Name, entry.line.Revision,
                ProductionTrackingRules.Status(entry.record.State))).ToArray();
    }

    private async Task<ProductionTrackingRecord> MutateAsync(Guid id, string actor, UserRole role,
        Func<ProductionTrackingState, ProductionTrackingState> change, CancellationToken ct,
        Func<ProductionTrackingState, bool>? alreadyApplied = null)
    {
        var current = await FindAsync(id, actor, role, ct);
        for (var attempt = 0; attempt < 8; attempt++)
        {
            if (alreadyApplied?.Invoke(current.State) == true) return current;
            ProductionTrackingRules.RequireActive(current.State);
            var updated = change(current.State);
            if (ReferenceEquals(updated, current.State)) return current;
            if (updated.Lots.Count > current.State.Lots.Count)
                await RequireAllocationReadyAsync(current.State, updated.Lots.Skip(current.State.Lots.Count).Select(lot => lot.LineId).ToArray(), ct);
            foreach (var lotId in updated.Movements.Where(item => current.State.Movements.All(old => old.Id != item.Id))
                .Select(item => item.LotId).Distinct())
                await ProductionDocumentGuard.RequireAsync(repository, updated, updated.Lots.Single(item => item.Id == lotId).LineId, ct);
            var candidate = current with { State = updated, RowVersion = current.RowVersion + 1 };
            if (await store.SaveAsync(candidate, current.RowVersion, ct)) return candidate;
            current = await FindAsync(id, actor, role, ct);
        }
        throw new PdmConflictException("生产记录正被其他人员更新，请刷新后重试。");
    }
}
