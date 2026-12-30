namespace Upton.Pdm.Domain;

public enum MaterialKind
{
    Electrical = 0,
    Standard = 1,
    NonStandard = 2,
    Product = 3,
    Unclassified = 4
}

public enum MaterialSupplyMode
{
    Purchase = 0,
    Manufacture = 1,
    Outsource = 2
}

public enum MaterialApprovalStatus
{
    Draft = 0,
    Approved = 1
}

public enum MaterialCodeApplicationStatus
{
    Pending = 0,
    Approved = 1,
    Rejected = 2,
    Withdrawn = 3
}

public enum MaterialCodeWorkflowState
{
    PendingApproval = 0,
    PendingMaterialSync = 1,
    MaterialSyncFailed = 2,
    PendingBomSync = 3,
    BomSyncFailed = 4,
    Completed = 5,
    Rejected = 6,
    Withdrawn = 7
}

public sealed record MaterialCodeRequestSnapshot(string Kind, string Name, string DrawingNumber, string Unit,
    string? Specification, string? Brand, string? Material, string? SurfaceTreatment, string? Weight, string? Remark)
{
    public static MaterialCodeRequestSnapshot Capture(BomItem item) => new(item.Kind.ToString(), item.Name, item.DrawingNumber,
        item.Unit, item.Specification, item.Brand, item.Material, item.SurfaceTreatment, item.Weight, item.Remark);

    public BomItem AsMaterialSource(Guid projectId, Guid bomItemId) =>
        new(bomItemId, projectId, Enum.Parse<BomKind>(Kind), 0, DrawingNumber, Name, 0, Unit, Material, Specification, "", true)
        { Brand = Brand, SurfaceTreatment = SurfaceTreatment, Weight = Weight, Remark = Remark };
}

public sealed record MaterialCodeApplication(
    Guid Id,
    Guid ProjectId,
    Guid? BomItemId,
    MaterialCodeApplicationStatus Status,
    string RequestedBy,
    DateTimeOffset RequestedAt,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? DecisionComment,
    Guid? MaterialId,
    string? MaterialCode,
    long RowVersion,
    ProjectBomHeaderKind? BomHeaderKind = null)
{
    public Guid? CompanyId { get; init; }
    public MaterialCodeRequestSnapshot? RequestSnapshot { get; init; }
    public string? BomItemName { get; init; }
    public string? ApplicationName { get; init; }
    public string? ProjectCode { get; init; }
    public string? ProjectName { get; init; }
    public string? CategoryCode { get; init; }
    public string? RequestedMaterialCode { get; init; }
    public string? Specification { get; init; }
    public string? Brand { get; init; }
    public string? Remark { get; init; }
    public MaterialCodeWorkflowState WorkflowState { get; init; } = MaterialCodeWorkflowState.PendingApproval;
    public Guid? SyncTaskId { get; init; }
    public MaterialSyncStatus? SyncStatus { get; init; }
    public string? SyncError { get; init; }
    public string? WorkflowMessage { get; init; }
    public MaterialCodeApprovalSnapshot? ApprovalWorkflow { get; init; }
    public bool? CanDecide { get; init; }
    public bool CanEmergencyDecide { get; init; }
}

public enum MaterialCodeResolutionStatus
{
    Matched = 0,
    NoMatch = 1,
    Ambiguous = 2,
    ApplicationPending = 3,
    ApplicationApproved = 4,
    Verified = 5,
    ValidationFailed = 6,
    CodeNotFound = 7,
    ApplicationBlocked = 8
}

public sealed record MaterialCodeResolution(
    Guid BomItemId,
    MaterialCodeResolutionStatus Status,
    PdmMaterial? Material,
    IReadOnlyList<PdmMaterial> Candidates,
    MaterialCodeApplication? Application)
{
    public IReadOnlyList<string> Issues { get; init; } = [];
    public bool HasArchivedDuplicate { get; init; }
}

public enum MaterialSyncStatus
{
    NotQueued = 0,
    PreviewReady = 1,
    Pending = 2,
    Succeeded = 3,
    Failed = 4,
    NeedsReview = 5,
    Superseded = 6
}

public enum MaterialSyncOperation
{
    Create = 0,
    Update = 1,
    SetAvailability = 2
}

public enum MaterialSyncBatchStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    PartiallySucceeded = 3,
    Failed = 4
}

public enum MaterialSyncBatchItemStatus
{
    Queued = 0,
    Running = 1,
    Succeeded = 2,
    Waiting = 3,
    Failed = 4
}

public sealed record MaterialSyncBatchItem(
    Guid Id,
    Guid BatchId,
    Guid TaskId,
    int Ordinal,
    MaterialSyncBatchItemStatus Status,
    string? Message,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    DateTimeOffset? LeaseExpiresAt);

public sealed record MaterialSyncBatch(
    Guid Id,
    MaterialSyncBatchStatus Status,
    string RequestedBy,
    UserRole RequestedRole,
    int TotalCount,
    int CompletedCount,
    int SucceededCount,
    int WaitingCount,
    int FailedCount,
    Guid? CurrentTaskId,
    string? CurrentMaterialCode,
    string? LastError,
    DateTimeOffset CreatedAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<MaterialSyncBatchItem> Items);

public sealed record MaterialSyncBatchClaim(
    MaterialSyncBatch Batch,
    MaterialSyncBatchItem Item,
    Guid? BomHeaderApplicationId = null,
    bool Automatic = false,
    bool Reclaimed = false);

public enum U9MaterialFullSyncStatus
{
    Running = 0,
    Succeeded = 1,
    PartiallySucceeded = 2,
    Failed = 3,
    Interrupted = 4
}

public enum MaterialDataSource
{
    Pdm = 0,
    U9C = 1
}

public enum MaterialMasterOwner
{
    Pdm = 0,
    U9C = 1
}

public enum MaterialAttachmentKind
{
    Model3D = 0,
    Document = 1,
    CoverImage = 2,
    Drawing2D = 3
}

public sealed record MaterialAttachment(
    Guid Id,
    Guid MaterialId,
    MaterialAttachmentKind Kind,
    string OriginalFileName,
    string StorageRoot,
    string StorageRelativePath,
    long FileLength,
    string Sha256,
    string UploadedBy,
    DateTimeOffset UploadedAt)
{
    public int VersionNumber { get; init; }
    public bool IsEnabled { get; init; }
    public bool IsRemoved { get; init; }
    public string? EnabledBy { get; init; }
    public DateTimeOffset? EnabledAt { get; init; }
}

public sealed record MaterialCategory(
    string Code,
    string Name,
    string? ParentCode,
    string? U9CategoryId,
    MaterialKind? PdmKind,
    MaterialSupplyMode DefaultSupplyMode,
    bool AllowCreate,
    bool IsVisible,
    bool IsActive,
    string NumberPrefix,
    int SequenceLength,
    string CounterScope,
    int SortOrder,
    string UpdatedBy,
    DateTimeOffset UpdatedAt,
    long RowVersion,
    long CurrentSequence = 0);

public sealed record MaterialCategoryRule(
    MaterialKind PdmKind,
    string U9CategoryCode,
    string U9CategoryName,
    MaterialSupplyMode DefaultSupplyMode,
    bool IsEnabled,
    string UpdatedBy,
    DateTimeOffset UpdatedAt);

public sealed record PdmMaterial(
    Guid Id,
    string MaterialCode,
    string Name,
    MaterialKind Kind,
    MaterialSupplyMode SupplyMode,
    string UnitCode,
    string? Specification,
    string? Material,
    string? Remark,
    string? Brand,
    string? SurfaceTreatment,
    decimal? Weight,
    string? WeightUnit,
    Guid? SourceBomItemId,
    MaterialApprovalStatus ApprovalStatus,
    string? ApprovedBy,
    DateTimeOffset? ApprovedAt,
    string? U9CategoryCode,
    string? U9ItemId,
    string? U9ItemCode,
    MaterialSyncStatus SyncStatus,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string UpdatedBy,
    DateTimeOffset UpdatedAt,
    long RowVersion,
    string? CategoryCode = null,
    bool IsArchived = false,
    string? ArchivedBy = null,
    DateTimeOffset? ArchivedAt = null,
    bool U9SyncConfirmed = false,
    MaterialDataSource SourceSystem = MaterialDataSource.Pdm,
    MaterialMasterOwner MasterOwner = MaterialMasterOwner.Pdm,
    DateTimeOffset? LastU9SyncedAt = null,
    string? PurchaseLink = null,
    int ReferenceCount = 0,
    string? SelectionAdvice = null,
    decimal? ReferencePrice = null,
    string? Model3DLink = null,
    string? DocumentLink = null,
    bool IsRecommended = false,
    Guid? CoverImageAttachmentId = null)
{
    public string? DisplayBrand { get; init; }
    public int Model3DAttachmentCount { get; init; }

    public int DocumentAttachmentCount { get; init; }
    public int Drawing2DAttachmentCount { get; init; }
    public int? EnabledDrawing2DVersion { get; init; }
    public int? EnabledModel3DVersion { get; init; }
    public string? U9ReconciliationMessage { get; init; }
    public DateTimeOffset? U9ReconciledAt { get; init; }
    public bool? U9IsEffective { get; init; }
}

public sealed record StandardLibraryCategory(
    Guid Id,
    string Name,
    Guid? ParentId,
    int SortOrder,
    bool IsActive,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string UpdatedBy,
    DateTimeOffset UpdatedAt,
    long RowVersion,
    string? Code = null)
{
    public string? IconKey { get; init; }
    public bool IsHidden { get; init; }
    public bool IsHiddenInNavigation { get; init; }
}

public sealed record StandardLibraryMembership(
    Guid CategoryId,
    Guid MaterialId,
    string AddedBy,
    DateTimeOffset AddedAt);

public sealed record StandardLibraryMaterial(
    PdmMaterial Material,
    IReadOnlyList<StandardLibraryCategory> Categories,
    MaterialAttachment? CoverImage,
    EngineeringKit? Kit = null,
    MaterialRelationTemplate? Relation = null, string? LibraryRemark = null, PurchaseCostDetail? PurchaseCost = null);

public sealed record StandardLibraryMaterialPage(
    IReadOnlyList<StandardLibraryMaterial> Items,
    int Total,
    int Page,
    int PageSize)
{
    public bool CanViewPurchaseCost { get; init; }
}

public sealed record MaterialRemovalResult(
    PdmMaterial Material,
    bool Deleted,
    bool Archived);

public sealed record MaterialSyncTask(
    Guid Id,
    Guid MaterialId,
    MaterialSyncOperation Operation,
    MaterialSyncStatus Status,
    string CorrelationId,
    string PayloadJson,
    string PayloadSha256,
    int AttemptCount,
    DateTimeOffset? NextAttemptAt,
    string? LastError,
    string? ResponsePreview,
    string? U9ItemId,
    string? U9ItemCode,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public string? MaterialCode { get; init; }
    public MaterialKind? MaterialKind { get; init; }
    public string? MaterialName { get; init; }
    public string? Specification { get; init; }
    public string? Brand { get; init; }
    public string? Remark { get; init; }
    public string? CategoryCode { get; init; }
    public Guid? ProjectId { get; init; }
    public string? ProjectCode { get; init; }
    public string? ProjectName { get; init; }
    public ProjectBomHeaderKind? BomHeaderKind { get; init; }
    public string? RequestedBy { get; init; }
    public DateTimeOffset? RequestedAt { get; init; }
    public string? CompletedBy { get; init; }
    public Guid? MaterialCodeApplicationId { get; init; }
}

public sealed record U9MaterialFullSyncCategoryResult(
    string CategoryCode,
    string CategoryName,
    int DiscoveredCount,
    int CreatedCount,
    int RefreshedCount,
    int SkippedCount,
    long MaximumSequence,
    bool Succeeded,
    string? Error,
    int InactivatedCount = 0,
    int ConflictCount = 0,
    int? ReferencePageSize = null,
    int? DetailBatchSize = null,
    int? U9Count = null,
    string? EnterpriseCode = null,
    string? OrganizationCode = null,
    int ReusedCount = 0);

public sealed record U9MaterialSyncProgress(
    string Scope, Guid CycleId, bool IsFull, bool Resuming, DateTimeOffset? LastFullAt,
    string? CategoryCode, string Stage, int Processed, int? Total, int Reused,
    DateTimeOffset UpdatedAt, long? RemainingSeconds = null);

public sealed record U9MaterialFullSyncRun(
    Guid Id,
    string TriggerKind,
    U9MaterialFullSyncStatus Status,
    IReadOnlyList<string> CategoryCodes,
    IReadOnlyList<U9MaterialFullSyncCategoryResult> CategoryResults,
    int CategoryCount,
    int CompletedCategoryCount,
    int DiscoveredCount,
    int CreatedCount,
    int RefreshedCount,
    int SkippedCount,
    int FailedCategoryCount,
    string? LastError,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    U9MaterialSyncProgress? Progress = null);

public sealed record U9MaterialIntegrationConfiguration(
    string BaseUrl,
    string EnterpriseCode,
    string OrganizationCode,
    string UserCode,
    string ClientId,
    string ClientSecretCiphertext,
    string ItemCreatePath,
    string ItemQueryPath,
    bool WriteEnabled,
    string? UpdatedBy,
    DateTimeOffset? UpdatedAt,
    string ItemModifyPath = "/webapi/ItemMaster/Modify",
    string ItemDeletePath = "/webapi/ItemMaster/Delete",
    IReadOnlyDictionary<string, string>? UnitCodeMappings = null,
    string CustomerQueryPath = "/webapi/GetCommonReference/Create",
    string BomCreatePath = "/webapi/BOM/Create",
    string BomQueryPath = "/webapi/BOM/Query",
    string BomModifyPath = "/webapi/BOM/Modify",
    string BomDeletePath = "/webapi/BOM/Delete",
    string BomBatchUnapprovePath = "/webapi/BOM/BatchUnApprove",
    string BomBipQueryPagePath = "/webapi/BOM/BIPQueryPage");

public sealed record U9MaterialIntegrationSettings(
    string BaseUrl,
    string EnterpriseCode,
    string OrganizationCode,
    string UserCode,
    string ClientId,
    bool ClientSecretConfigured,
    string ItemCreatePath,
    string ItemQueryPath,
    bool WriteEnabled,
    string? UpdatedBy,
    DateTimeOffset? UpdatedAt,
    string ItemModifyPath = "/webapi/ItemMaster/Modify",
    string ItemDeletePath = "/webapi/ItemMaster/Delete",
    IReadOnlyDictionary<string, string>? UnitCodeMappings = null,
    string CustomerQueryPath = "/webapi/GetCommonReference/Create",
    string BomCreatePath = "/webapi/BOM/Create",
    string BomQueryPath = "/webapi/BOM/Query",
    string BomModifyPath = "/webapi/BOM/Modify",
    string BomDeletePath = "/webapi/BOM/Delete",
    string BomBatchUnapprovePath = "/webapi/BOM/BatchUnApprove",
    string BomBipQueryPagePath = "/webapi/BOM/BIPQueryPage");

public sealed record MaterialCodeApprovalNode(Guid Id, int Order, ApprovalStage Stage, string Name,
    IReadOnlyList<string> Assignees, ApprovalDecision? Decision = null, string? DecisionBy = null,
    string? Comment = null, DateTimeOffset? DecidedAt = null, bool IsEmergencySubstitute = false)
{
    public IReadOnlyList<ApprovalDepartmentBranch> Departments { get; init; } = [];
    public bool RequireAllApprovers { get; init; }
    public ApprovalNodePolicy? Policy { get; init; }
    public ApprovalCopyDelivery? CopyOnApproval { get; init; }
    public IReadOnlyList<ApprovalNoteRevision> NoteHistory { get; init; } = [];
    public IReadOnlyList<ApprovalSignature> Signatures { get; init; } = [];

    public bool CanSign(string actor) =>
        Decision is null && (Departments.Count > 0 ? Departments.Any(d => d.CanSign(actor)) : Assignees.Contains(actor, StringComparer.OrdinalIgnoreCase)
        && !Signatures.Any(signature => string.Equals(signature.Actor, actor, StringComparison.OrdinalIgnoreCase)));
}

public sealed record ApprovalSignature(string Actor, string? Comment, DateTimeOffset SignedAt);

public sealed record MaterialCodeApprovalSnapshot(string Code, int Version,
    IReadOnlyList<MaterialCodeApprovalNode> Nodes, IReadOnlyList<string> EmergencyRoleCodes);
