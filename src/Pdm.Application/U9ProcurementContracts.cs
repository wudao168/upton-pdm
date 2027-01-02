using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public static class U9ProcurementRecordKinds
{
    public const string PurchaseRequisition = "PR";
    public const string PurchaseOrder = "PO";
    public const string Receipt = "RCV";
    public const string MaterialIssue = "ISSUE";
    public const string MiscShipment = "MISC";
    public const string TransferReceipt = "TRANSFER";
    public const string DirectStockIssue = "DIRECT";
    public const string DeemedStockReceipt = "STOCKIN";

    public static bool IsOutbound(string kind) => kind is MaterialIssue or MiscShipment or DirectStockIssue;
}

public sealed record U9ProcurementSourceRow(
    string OrganizationCode,
    string RecordKind,
    string LineId,
    string? SourcePrLineId,
    string DocumentNumber,
    int LineNumber,
    int LineStatus,
    bool IsCanceled,
    DateTimeOffset? BusinessDate,
    string MaterialCode,
    string ItemName,
    string? Specification,
    string? Brand,
    string? ProjectCode,
    string? ProjectName,
    string? Subproject,
    decimal RequestedQuantity,
    decimal ApprovedQuantity,
    decimal PurchaseQuantity,
    decimal ArrivedQuantity,
    string? PurchaseRemark,
    DateTimeOffset? DeliveryDate,
    DateTimeOffset? LatestDeliveryDate)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Guid? RetainFromSnapshot { get; init; }
    public decimal? OrderNetAmount { get; init; }
    public string? SourcePoLineId { get; init; }
    public DateTimeOffset? SourceCreatedAt { get; init; }
    public string? BuyerName { get; init; }
    public DateTimeOffset? MovementDate { get; init; }
    public decimal? MovementQuantity { get; init; }
    public string? MovementUnit { get; init; }
}

public sealed record U9ProcurementQueryResult(
    int ResponseCode,
    bool Success,
    string? ResponseMessage,
    IReadOnlyList<U9ProcurementSourceRow> Rows);

public sealed record ProcurementListScope(string RootCode, string? ChildCode, IReadOnlyCollection<string> MaterialCodes)
{
    public string QueryCode => ChildCode ?? RootCode;

    public bool ContainsProject(string? project, string? subproject, bool movement = false)
    {
        static bool Same(string? left, string? right) => string.Equals(left?.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (ChildCode is null) return Same(project, RootCode) && string.IsNullOrWhiteSpace(subproject);
        return Same(project, ChildCode) || (Same(project, RootCode) || movement && string.IsNullOrWhiteSpace(project))
            && Same(subproject, ChildCode);
    }
}

public sealed class U9ProcurementSyncTuning
{
    public int IdleMinutes { get; init; } = 15;
    public int PageSize { get; init; } = 1000;
    public int ScopeBatchSize { get; init; } = 500;
    // 仅用于备料同步出现 500 的明细页。限制额外查询，避免接口整体异常时逐行重试。
    public int SplitRequestLimit { get; init; } = 64;
    public int[]? SplitBatchSizes { get; init; }
    // 单个实体内最多同时读项目号与制番号。设为 1 时按原先顺序读取。
    public int MaxConcurrentQueries { get; init; } = 2;
    public int ShipmentBatchSize { get; init; } = 500;
    public int SnapshotBatchSize { get; init; } = 100;
    public int FullCheckHours { get; init; } = 168;
    public bool UseVersionIndex { get; init; } = true;
    public bool Resume { get; init; } = true;
    public int ReadSlot { get; init; } = 1;
    public int SharedPurchaseOrderRows { get; init; } = 10000;
    public int SharedPurchaseOrderSeconds { get; init; } = 1800;
}

public interface IU9ProcurementClient
{
    Task<U9ProcurementQueryResult> QueryProcurementAsync(
        string baseUrl,
        string path,
        string token,
        string organizationCode,
        IReadOnlyCollection<string> projectCodes,
        CancellationToken cancellationToken,
        Func<CancellationToken, Task<string>>? renew = null,
        Action? pageRead = null,
        U9ProcurementTimings? timings = null,
        ProcurementReadCycle? cycle = null,
        ProcurementListScope? listScope = null,
        U9AuthenticationRequest? purchaseOrderSource = null);
}

public sealed record U9ProcurementSyncSettings(
    bool AutoSyncEnabled,
    int SyncIntervalMinutes,
    string QueryPath,
    Guid? CurrentSnapshotRunId,
    string? UpdatedBy,
    DateTimeOffset? UpdatedAt);

public sealed record U9ProcurementSyncRun(
    Guid Id,
    string TriggerKind,
    U9InventorySyncStatus Status,
    int SourceRowCount,
    int StoredRowCount,
    int ProjectCount,
    string? LastError,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt)
{
    public DateTimeOffset? SnapshotAt { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ProcurementReadCycle? ReadCycle { get; init; }
    public U9ProcurementProgress? SavedProgress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public ProcurementSyncScope? RefreshScope { get; init; }
    public int DocumentBand { get; init; }
}

public sealed record U9ProcurementSnapshotRow(
    Guid SnapshotRunId,
    string OrganizationCode,
    string RecordKind,
    string LineId,
    string? SourcePrLineId,
    string DocumentNumber,
    int LineNumber,
    int LineStatus,
    bool IsCanceled,
    DateTimeOffset? BusinessDate,
    string MaterialCode,
    string ItemName,
    string? Specification,
    string? Brand,
    string? ProjectCode,
    string? ProjectName,
    string? Subproject,
    decimal RequestedQuantity,
    decimal ApprovedQuantity,
    decimal PurchaseQuantity,
    decimal ArrivedQuantity,
    string? PurchaseRemark,
    DateTimeOffset? DeliveryDate,
    DateTimeOffset? LatestDeliveryDate,
    DateTimeOffset RefreshedAt)
{
    public decimal? OrderNetAmount { get; init; }
    public string? SourcePoLineId { get; init; }
    public DateTimeOffset? SourceCreatedAt { get; init; }
    public string? BuyerName { get; init; }
    public DateTimeOffset? MovementDate { get; init; }
    public decimal? MovementQuantity { get; init; }
    public string? MovementUnit { get; init; }
}

public sealed record ProcurementReturnReview(Guid Id, Guid ProjectId, string OrganizationCode, string MaterialCode,
    string PoLineId, string EvidenceKey, string Status, decimal ReturnedQuantity, decimal ConfirmedReplacementQuantity,
    string Note, string ReviewedBy, DateTimeOffset ReviewedAt);

public sealed record ProcurementReturnReviewRequest(string OrganizationCode, string MaterialCode, string PoLineId,
    string EvidenceKey, Guid? ReviewId, string Status, decimal ReturnedQuantity, decimal ConfirmedReplacementQuantity, string Note);

public sealed record ProcurementReturnLine(string OrganizationCode, string PoLineId, string PoNumber, int LineNumber,
    decimal PurchaseQuantity, decimal ReceivedQuantity, decimal ReturnedQuantity, decimal ConfirmedReplacementQuantity,
    string Status, string EvidenceKey, Guid? ReviewId, string Note, bool CanReview)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal Guid SnapshotRunId { get; init; }
}

public interface IU9ProcurementRepository
{
    Task<IReadOnlyList<ProcurementReturnReview>> ListReturnReviewsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<bool> SaveReturnReviewAsync(ProcurementReturnReview review, Guid? expectedReviewId, Guid snapshotRunId, CancellationToken cancellationToken);
    Task<U9ProcurementSyncSettings> GetSettingsAsync(CancellationToken cancellationToken);
    Task<U9ProcurementSyncSettings> SaveSettingsAsync(U9ProcurementSyncSettings settings, CancellationToken cancellationToken);
    Task<U9ProcurementSyncRun?> GetLatestRunAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<U9ProcurementSyncRun>> ListRunsAsync(string? trigger, int limit, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<U9ProcurementSyncRun>>([]);
    Task<DateTimeOffset?> LastDocumentCheckAsync(string trigger, int band, CancellationToken ct) =>
        Task.FromResult<DateTimeOffset?>(null);
    Task<U9ProcurementSyncRun> SaveRunAsync(U9ProcurementSyncRun run, CancellationToken cancellationToken);
    Task ReplaceSnapshotAsync(Guid snapshotRunId, IReadOnlyList<U9ProcurementSourceRow> rows, DateTimeOffset refreshedAt,
        CancellationToken cancellationToken, U9ProcurementSyncRun? completion = null);
    Task<IReadOnlyList<U9ProcurementSnapshotRow>> ListForProjectAsync(string rootProjectCode, string? subprojectCode, CancellationToken cancellationToken);
}

public sealed record ProcurementDocumentDetail(
    string Kind,
    string DocumentNumber,
    int LineNumber,
    string LineStatus,
    int RawLineStatus,
    bool IsCanceled,
    decimal Quantity,
    decimal ArrivedQuantity,
    string? Remark,
    DateTimeOffset? BusinessDate,
    DateTimeOffset? DeliveryDate,
    DateTimeOffset? LatestDeliveryDate,
    string MatchKind);

public sealed record WarehouseMovementDetail(
    string Kind, string DocumentNumber, int LineNumber,
    DateTimeOffset Date, decimal Quantity, string? Unit)
{
    public string? LineId { get; init; }
}

public sealed record ProjectProcurementTrackingItem(
    int Sequence,
    string ProjectCode,
    string? SubprojectCode,
    string MaterialCode,
    string MaterialName,
    string? Specification,
    string? Remark,
    string? Brand,
    decimal? Quantity,
    string BomKind,
    string? ReleasePackageNumber,
    IReadOnlyList<string> PurchaseRequisitionNumbers,
    string PurchaseRequisitionStatus,
    DateTimeOffset? PurchaseRequisitionDeliveryDate,
    IReadOnlyList<string> PurchaseOrderNumbers,
    string PurchaseOrderStatus,
    decimal PurchaseQuantity,
    decimal ArrivedQuantity,
    string? PurchaseRemark,
    DateTimeOffset? PurchaseDeliveryDate,
    DateTimeOffset? LatestDeliveryDate,
    decimal? RequestedQuantity,
    decimal? ApprovedQuantity,
    IReadOnlyList<ProcurementDocumentDetail> Details)
{
    public bool IsDemandCanceled { get; init; }
    public bool IsPurchase => Manufacturing is null;
    public decimal? PurchaseDemand { get; init; }
    public decimal? PurchaseGap { get; init; }
    public decimal? PurchaseExcess { get; init; }
    public decimal? EffectivePurchaseQuantity { get; init; }
    public decimal? EffectiveArrivedQuantity { get; init; }
    public bool ReturnReviewRequired { get; init; }
    public bool IsReturnLinePending { get; init; }
    internal bool IsOutsideDemand { get; init; }
    public IReadOnlyList<ProcurementReturnLine> ReturnLines { get; init; } = [];
    public bool HasDeliveryDelay { get; init; }
    public IReadOnlyList<BomFileReference> Files { get; init; } = [];
    public bool FilesFromCurrentBom { get; init; }
    public DateTimeOffset? PurchaseRequisitionCreatedAt { get; init; }
    public string? BuyerName { get; init; }
    public IReadOnlyList<WarehouseMovementDetail> WarehouseMovements { get; init; } = [];
    public bool IsWarehouseMovementRow { get; init; }
    public bool IsFullyReceived { get; init; }
    public string? ImpactStage { get; init; }
    public DateOnly? AssemblyStartDate { get; init; }
    public DateOnly? CommissioningStartDate { get; init; }
    public ManufacturingTracking? Manufacturing { get; init; }
}

public sealed record ManufacturingRound(int Number, decimal Rework, decimal Returned, decimal Delivered, decimal Received,
    decimal Inspected, DateOnly? Promise, DateOnly? LastContact, DateOnly? NextContact);
public sealed record ManufacturingHold(string Stage, decimal Quantity);
public sealed record ExternalMaterialProgress(decimal PendingDelivery, decimal PendingReceipt, decimal PendingInspection,
    decimal PendingResubmit, decimal PendingReentry, decimal PendingReinspection, decimal Scrapped, string? Node, bool NodeLate,
    int? Issues, DateOnly? LastContact, DateOnly? NextContact, DateOnly? ReworkPromise, ManufacturingRound[] Rounds)
{
    public ManufacturingHold[] Holds { get; init; } = [];
}
public sealed record ManufacturingBatch(Guid Id, string Route, decimal Quantity, string Status,
    string? Supplier, string? Assignee, DateOnly? PromisedOn, decimal DeliveredQuantity,
    decimal SubmittedQuantity, decimal QualifiedQuantity, decimal IssuedQuantity,
    IReadOnlyList<ProductionMovement> History)
{
    public decimal ConcededQuantity { get; init; }
    public ExternalMaterialProgress? External { get; init; }
}

public sealed record ManufacturingTracking(Guid ReleasePackageId, Guid LineId, string Revision,
    DateTimeOffset PublishedAt, DateTimeOffset? ReceivedAt, string Status,
    decimal AssignedQuantity, decimal SubmittedQuantity, decimal QualifiedQuantity, decimal IssuedQuantity,
    DateOnly? RequiredOn, DateOnly? ForecastOn, string? Responsible, string? Suppliers, string? LatestNote,
    DateTimeOffset? QualifiedAt, DateTimeOffset? IssuedAt, IReadOnlyList<ManufacturingBatch> Batches)
{
    public string FlowStatus { get; init; } = "Active";
    public decimal ConcededQuantity { get; init; }
}

public sealed record ProjectProcurementTrackingResult(
    Guid ProjectId,
    string ProjectCode,
    string? SubprojectCode,
    IReadOnlyList<ProjectProcurementTrackingItem> Items,
    DateTimeOffset? LastSuccessfulRefreshAt,
    string? LastRefreshError,
    bool HasPublishedBom)
{
    public string? ManufacturingVersion { get; init; }
    public DateTimeOffset? ManufacturingReadAt { get; init; }
    public string? ProcurementSyncStatus { get; init; }
    public bool SnapshotPredatesRelease { get; init; }
    public bool CanConfirmReturns { get; init; }
}
