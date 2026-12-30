using System.Text.Json.Serialization;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed record LoginRequest(string Username, string Password, string? ClientInstanceId = null, string? ClientType = null, string? NewPassword = null);

public sealed record ResumeSessionRequest(string ResumeToken, string? ClientInstanceId = null, bool DesktopHandoff = false, string? ClientType = null);

public sealed record CompanyOption(Guid Id, string Name, string Code);

public sealed record LoginResponse(
    string AccessToken,
    DateTimeOffset ExpiresAt,
    string ResumeToken,
    string Username,
    string DisplayName,
    string Role,
    IReadOnlyList<string> Permissions,
    Guid PrimaryCompanyId,
    Guid ActiveCompanyId,
    string ActiveCompanyName,
    bool CrossCompanyView,
    IReadOnlyList<CompanyOption> AccessibleCompanies,
    IReadOnlyList<string>? Roles = null);

public sealed record PasswordResetRequest(string Username, string DisplayName);

public sealed record ChangePasswordRequest(string CurrentPassword, string Password);

public sealed record SetCompanyPasswordChangeScheduleRequest(Guid CompanyId, bool Enabled, long ExpectedVersion);

public sealed record UpdateProfileRequest(string? Landline, string? MobilePhone, string? Email, string? Gender, string? Nickname, string? Theme);

public sealed record CreateManagedUserRequest(
    string Username,
    string DisplayName,
    string Password,
    string Role,
    bool IsActive = true,
    Guid CompanyId = default,
    bool CrossCompanyView = false,
    IReadOnlyList<Guid>? AccessibleCompanyIds = null,
    IReadOnlyList<string>? Roles = null);

public sealed record UpdateManagedUserRequest(
    string DisplayName,
    string Role,
    bool IsActive = true,
    Guid CompanyId = default,
    bool CrossCompanyView = false,
    IReadOnlyList<Guid>? AccessibleCompanyIds = null,
    IReadOnlyList<string>? Roles = null);

public sealed record CreateProjectRequest(
    Guid OrganizationId,
    string ProjectTypeCode,
    int EquipmentTypeCode,
    Guid CustomerId,
    string Name,
    string? ProjectAlias,
    DateOnly? SignedDate,
    int Quantity,
    string BomItemCategoryCode = "0302",
    IReadOnlyList<CreateSubprojectItem?>? Children = null);

public sealed record CreateSubprojectRequest(
    string? Name = null,
    string? ProjectAlias = null,
    int Quantity = 0,
    int? EquipmentTypeCode = null,
    IReadOnlyList<CreateSubprojectItem?>? Items = null);

public sealed record CopyProjectContentRequest(
    Guid SourceProjectId,
    bool CopyModels = true,
    bool CopyDrawings = true,
    bool CopyBom = true,
    bool CopyValidationItems = true,
    IReadOnlyList<Guid>? FolderIds = null,
    string? PlannedOutsideReviewToken = null,
    IReadOnlyList<ProjectCopyBomConfirmation?>? PlannedOutsideConfirmations = null,
    string? DesignReviewToken = null);

public sealed record UpdateProjectDetailsRequest(
    Guid? OrganizationId,
    string? ProjectTypeCode,
    int? EquipmentTypeCode,
    Guid? CustomerId,
    string Name,
    string? ProjectAlias,
    DateOnly? SignedDate,
    int Quantity,
    ProjectDetailsSnapshot? Expected = null,
    IReadOnlyList<ChildProjectDetailsEdit?>? Children = null,
    NewChildProjectsInEdit? NewChildren = null);

public sealed record UpdateOrganizationCountersRequest(int CurrentProjectSequence, int CurrentSerialSequence);

public sealed record UpdateCrmIntegrationRequest(
    string BaseUrl,
    string Username,
    string? Password,
    bool AutoSyncEnabled = false,
    int AutoSyncIntervalMinutes = 60);

public sealed record SaveEquipmentTypeRequest(string Name, bool IsActive = true);
public sealed record SetEquipmentTypesActiveRequest(IReadOnlyList<int>? Codes, bool? IsActive);

public sealed record UpdateSystemSettingsRequest(
    string VaultRoot,
    string ReleaseRoot,
    string? MaterialAttachmentRoot = null,
    int CheckoutHeartbeatSeconds = 60,
    int CheckoutLeaseMinutes = 5,
    int CheckoutOfflineGraceMinutes = 30,
    int CheckoutReminderHours = 4,
    int CheckoutStrongReminderHours = 8,
    int CheckoutOverdueHours = 24,
    int CheckoutForceReleaseHours = 48,
    string BomDrawingNumberProperty = "物料编码",
    string BomNameProperty = "物料名称",
    string BomDescriptionProperty = "备注信息",
    string BomMaterialProperty = "材质",
    string BomSpecificationProperty = "型号",
    string BomUnitProperty = "单位",
    string BomBrandProperty = "品牌",
    string BomSurfaceTreatmentProperty = "表面处理",
    string BomWeightProperty = "重量",
    IReadOnlyList<BomPropertyMapping>? BomPropertyMappings = null,
    BomValidationRules? ValidationRules = null,
    ReleaseApprovalSettings? ApprovalWorkflows = null,
    MaterialCodeApprovalSettings? MaterialCodeApproval = null,
    IReadOnlyList<string>? ReleaseChangeReasonTypes = null,
    IReadOnlyDictionary<string, string>? ReleaseChangeReasonLabels = null,
    FormalSupplementPolicies? FormalSupplementPolicies = null,
    DrawingQrPolicy? DrawingQrPolicy = null,
    PreviewConversionSettings? PreviewConversion = null,
    bool? CheckoutAutoReleaseEnabled = null,
    int? CheckoutIdleReleaseMinutes = null,
    int? CheckoutReleaseCountdownSeconds = null,
    PdfTitleBlockFillSettings? PdfTitleBlockFill = null,
    int? CheckoutOverdueReleaseGraceHours = null,
    IReadOnlyList<string>? ReleaseAssessmentReasonTypes = null);

public sealed record SetBomEmptyDeclarationRequest(bool DeclaredEmpty);

public sealed record PreviewAgentProbeResult(bool Ok, string Message, string? Machine, bool? WorkerExists, string? WorkerPath);

/// <summary>测试转图服务器时使用页面上当前填写的值（未保存也可以测试）。</summary>
public sealed record PreviewAgentProbeRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] PreviewConversionMode? Mode = null,
    string? AgentUrl = null,
    string? AgentToken = null,
    int? TimeoutMinutes = null);

/// <summary>转图电脑上的安装程序登记自己时提交的信息。</summary>
public sealed record PreviewAgentRegisterRequest(string AgentUrl, string AgentToken, int TimeoutMinutes, string? Name = null);
public sealed record PreviewAgentUnregisterRequest(string? AgentUrl = null);

public sealed record PreviewAgentRegisterResult(bool Ok, string AgentUrl, int TimeoutMinutes, string Message);

/// <summary>图纸转出打包下载：可按发布包筛选，并只下载选中的图档（都不传表示全部已转出文件）。</summary>
public sealed record ReleasePreviewArchiveRequest(Guid? ReleasePackageId = null, IReadOnlyList<Guid>? DocumentIds = null);

public sealed record ReleasePreviewRetryRequest(IReadOnlyList<Guid>? DocumentIds = null, bool StampOnly = false);

/// <summary>图纸转出明细：单个图档的目标格式、成功/失败与失败原因。</summary>
public sealed record ReleasePreviewItemResult(
    Guid ReleasePackageId,
    string ReleasePackageNumber,
    Guid DocumentId,
    string DrawingNumber,
    string FileName,
    string Kind,
    string Format,
    bool Succeeded,
    long FileLength,
    string? Error);

/// <summary>单项转图重试结果。</summary>
public sealed record ReleasePreviewItemRetryResult(bool Ok, ReleasePreviewItemResult Item, string Message);

public sealed record ReleasePreviewItemsRetryResult(bool Ok, IReadOnlyList<ReleasePreviewItemResult> Items, string Message);

/// <summary>
/// <paramref name="AssignedReviewers"/> 必须至少指定一位审核人；审核权限仅用于校验指定人员是否有资格处理该节点。
/// <paramref name="AssignedReviewer"/> 兼容旧客户端提交的单值指定审核人，仍必须提供其中之一。
/// </summary>
public sealed record CreateDrawingReviewRequest(IReadOnlyList<Guid>? ModelDocumentIds, IReadOnlyList<string>? AssignedReviewers, string? AssignedReviewer = null);

public sealed record WithdrawDrawingReviewRequest(string Reason);

public sealed record AbandonDrawingReviewWritebacksRequest(string Reason);

public sealed record AddDrawingReviewMarkupRequest(
    Guid ItemId,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DrawingReviewTarget Target,
    string? ViewName,
    decimal? NormalizedX,
    decimal? NormalizedY,
    string Text,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DrawingReviewMarkupSeverity Severity);

public sealed record DecideDrawingReviewTargetRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DrawingReviewTarget Target,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DrawingReviewDecision Decision,
    string? Comment);

public sealed record DecideDrawingReviewSupervisorRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] DrawingReviewDecision Decision,
    string? Comment);

public sealed record SetProjectPositionMembersRequest(IReadOnlyDictionary<string, IReadOnlyList<string>> Members);

public sealed record SaveProjectOrganizationRequest(string Name, string ProjectCompanyCode, string ModelCompanyCode, bool IsActive = true);

public sealed record SaveOrganizationUnitRequest(
    Guid OrganizationId,
    Guid? ParentUnitId,
    string Code,
    string Name,
    OrganizationUnitKind Kind,
    bool IsActive = true,
    int SortOrder = 0,
    bool CanManufacture = false,
    bool CanArchiveStandardLibrary = false);

public sealed record UpdateOrganizationMembershipsRequest(IReadOnlyList<Guid> UnitIds, Guid? PrimaryUnitId);

public sealed record UpdateOrganizationUnitManagersRequest(string PrimaryManager, IReadOnlyList<string> CollaborativeManagers);

public sealed record UpdateProjectExecutionUnitRequest(Guid ExecutionUnitId);

public sealed record UpdateMainProjectStaffingRequest(
    string PrimaryProjectManager,
    IReadOnlyList<string> CollaborativeProjectManagers,
    string? DesignLead = null,
    IReadOnlyList<string>? DesignLeads = null);

public sealed record UpdateChildProjectDesignersRequest(IReadOnlyList<string> Designers);

public sealed record UpdateProjectPhaseOwnersRequest(IReadOnlyDictionary<string, string> PhaseOwners);

public sealed record UpdateChildProjectManagerRequest(string ProjectManager);

public sealed record AddProjectManagerNoteRequest(string Content);

public sealed record CreateProjectTodoRequest(string Content, DateOnly? DueDate, IReadOnlyList<string>? RecipientUsernames, Guid? SourceNoteId = null);

public sealed record RegisterDocumentRequest(
    string DrawingNumber,
    string Name,
    string FileName,
    DocumentKind Kind,
    Guid? FolderId = null,
    Guid? RelatedModelDocumentId = null,
    string? SourceSha256 = null,
    bool AllowDuplicateContent = false,
    string? DuplicateReason = null);

public sealed record DocumentRegistrationCandidateRequest(
    string CandidateKey,
    string FileName,
    DocumentKind Kind,
    string SourceSha256);

public sealed record DocumentRegistrationPreflightRequest(
    IReadOnlyList<DocumentRegistrationCandidateRequest> Candidates);

public sealed record SaveFolderPermissionRequest(FolderPrincipalType PrincipalType, string PrincipalKey, FolderAccess Access);

public sealed record SaveFolderTemplateNodeRequest(
    string FolderKey,
    string Name,
    int SortOrder,
    bool InheritPermissions,
    IReadOnlyList<SaveFolderPermissionRequest> Permissions);

public sealed record SaveFolderTemplateRequest(IReadOnlyList<SaveFolderTemplateNodeRequest> Nodes);

public sealed record SaveProjectFolderPermissionsRequest(IReadOnlyList<SaveFolderPermissionRequest> Permissions);

public sealed record CheckoutRequest(Guid SessionId, string MachineName, Guid? DrawingReviewWritebackId = null);
public sealed record ReserveArchiveDocumentRequest(RegisterDocumentRequest Document, Guid SessionId, string MachineName);
public sealed record CancelArchiveRegistrationRequest(Guid SessionId, Guid? ProjectId = null);

public sealed record EditSessionHeartbeatRequest(string MachineName, IReadOnlyList<Guid> DocumentIds);

public sealed record EditLockActionRequest(string Reason);
public sealed record ForceEditReleaseRequest(string Reason, Guid? SessionId = null, DateTimeOffset? CheckedOutAt = null);
public sealed record EmergencyEditReleaseRequest(Guid SessionId, DateTimeOffset CheckedOutAt, string Reason);
public sealed record AutoEditReleaseRequest(Guid SessionId, DateTimeOffset CheckedOutAt, Guid BaseVersionId, string Sha256);
public sealed record CloseEditRequest(Guid SessionId, DateTimeOffset CheckedOutAt, string Sha256, bool DraftPreserved);

public sealed record LifecycleActionRequest(string Comment);

public sealed record CheckInRequest(
    Guid ProjectId,
    DocumentReferenceNode Root,
    string Comment,
    string StorageRelativePath,
    long FileLength,
    string Sha256,
    IReadOnlyDictionary<string, string?>? Properties,
    Guid CheckoutSessionId,
    bool IsProjectRoot = false,
    bool ForceVersion = false,
    string? DrawingNumber = null,
    string? Name = null,
    string? FileName = null,
    Guid? DrawingReviewWritebackId = null,
    Guid? ExpectedVersionId = null,
    bool DeferBomRefresh = false,
    bool KeepEditing = false,
    string? HandoffTo = null);

public sealed record CheckInPreflightRequest(
    Guid ProjectId,
    DocumentReferenceNode Root,
    IReadOnlyDictionary<string, string?>? Properties,
    Guid CheckoutSessionId,
    bool IsProjectRoot = false,
    string? DrawingNumber = null,
    string? Name = null,
    string? FileName = null,
    Guid? DrawingReviewWritebackId = null,
    Guid? ExpectedVersionId = null,
    IReadOnlyList<Guid>? PlannedDocumentIds = null,
    bool KeepEditing = false,
    string? HandoffTo = null);

public sealed record CompleteEditRequest(string Sha256, Guid CheckoutSessionId);
public sealed record ArchiveBatchFileRequest(Guid DocumentId, CheckInRequest Request);
public sealed record ArchiveBatchRequest(Guid BatchId, Guid CheckoutSessionId, IReadOnlyList<ArchiveBatchFileRequest> Files);

public sealed record DiscardCheckoutRequest(Guid CheckoutSessionId);

public sealed record RestoreVersionRequest(string ChangeNote, Guid? OperationId = null, Guid? ExpectedVersionId = null, Guid? CheckoutSessionId = null);

public sealed record PublishDocumentVersionRequest(Guid SourceVersionId, Guid ReleasePackageId, Guid ApprovalTaskId);

public sealed record CreateControlledOpenManifestRequest(Guid? VersionId, bool ReleasedOnly, bool ForEdit, bool ResolveLegacyReferences = false, bool TreeScopeOnly = false, bool AllowMissingComponents = false, bool UseLatestModelReferences = false, bool IncludeReferenceScopeStamp = false);

public sealed record CreateReleasePackageRequest(
    Guid ProjectId,
    Guid? ReferenceSnapshotId = null,
    string? Number = null,
    string? ProcessReviewer = null,
    string? Approver = null,
    string? ChangeNumber = null,
    string? ChangeReason = null,
    string? EffectiveSerialFrom = null,
    string? EffectiveSerialTo = null,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ReleaseScope Scope = ReleaseScope.LegacyCombined,
    IReadOnlyList<Guid>? SelectedBomItemIds = null,
    IReadOnlyDictionary<Guid, decimal>? SelectedBomItemQuantities = null,
    int WholeSetMultiplier = 1,
    string DrawingPriority = "Normal",
    DateOnly? DrawingRequiredOn = null,
    IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? DrawingDeliveryOverrides = null,
    IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? BomItemDeliveryOverrides = null,
    Guid? RootDocumentId = null,
    IReadOnlyList<Guid>? ConfirmedRemovedBomItemIds = null,
    IReadOnlyList<Guid>? RelatedOplIssueIds = null,
    int? ReleaseSets = null,
    int? ExpectedPublishedSets = null,
    BomSetReleaseRequest? SetRequest = null);

public sealed record UpdateReleasePackageDraftRequest(
    string? ChangeReason = null,
    IReadOnlyList<Guid>? SelectedBomItemIds = null,
    IReadOnlyDictionary<Guid, decimal>? SelectedBomItemQuantities = null,
    int WholeSetMultiplier = 1,
    string? DrawingPriority = null,
    DateOnly? DrawingRequiredOn = null,
    IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? DrawingDeliveryOverrides = null,
    IReadOnlyDictionary<Guid, DrawingDeliveryOverride>? BomItemDeliveryOverrides = null,
    IReadOnlyList<Guid>? ConfirmedRemovedBomItemIds = null,
    IReadOnlyList<Guid>? RelatedOplIssueIds = null,
    int? ReleaseSets = null,
    int? ExpectedPublishedSets = null);

public sealed record UpdateDrawingDeliveryRequest(string Priority, DateOnly RequiredOn);

public sealed record ProductionDrawingArchiveSelection(Guid ReleasePackageId, Guid DocumentId, Guid VersionId, Guid? DeliveryId = null, bool HistoryConfirmed = false);
public sealed record ProductionDrawingArchiveRequest(IReadOnlyList<Guid> VersionIds, string Format)
{
    public IReadOnlyList<ProductionDrawingArchiveSelection> Items { get; init; } = [];
}

public sealed record EmergencyApprovalRequest(
    [property: JsonConverter(typeof(JsonStringEnumConverter))] ApprovalDecision Decision,
    string Reason);

public sealed record ReplaceBomRequest(IReadOnlyList<BomItemInput> Items, IReadOnlyList<BomSummaryEdit>? SummaryRows = null, IReadOnlyList<Guid>? SummaryOrder = null,
    IReadOnlyList<BomConfigurationQuantityChange>? ConfigurationQuantities = null, string? EditBase = null);
public sealed record UpdateBomMultiplierRequest(int Multiplier, int ExpectedMultiplier);
public sealed record ConfirmBomReleaseRequest(IReadOnlyDictionary<Guid, string> Tokens, bool Confirmed, string? Reason);

public sealed record ResolveBomItemRequest(
    string Action,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] BomKind? TargetKind = null,
    string? Reason = null, string? ExpectedToken = null);

public sealed record BatchUpdateBomItemsRequest(
    IReadOnlyList<Guid> ItemIds,
    IReadOnlyList<string> Fields,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] BomKind? TargetKind = null,
    string? Unit = null,
    string? DrawingNumber = null,
    string? Name = null,
    string? Specification = null,
    string? Remark = null,
    string? Brand = null,
    string? Material = null,
    string? SurfaceTreatment = null,
    string? Weight = null,
    decimal? Quantity = null,
    string? Revision = null,
    bool? Complete = null,
    string? HeatTreatment = null,
    string? ImpactStage = null);

public sealed record BatchDeleteBomItemsRequest(IReadOnlyList<Guid> ItemIds, string Reason,
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record BatchRestoreBomItemsRequest(IReadOnlyList<Guid> ItemIds, string Mode = "Original",
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record PermanentlyDeleteManualBomItemsRequest(IReadOnlyList<Guid> ItemIds,
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record SetBomReleaseExclusionRequest(
    IReadOnlyList<Guid> ItemIds,
    bool Excluded,
    string? Reason = null);

public sealed record RestoreBomItemsFromSourceRequest(IReadOnlyList<Guid> ItemIds);

public sealed record ReclassifyBomItemsFromSourceRequest(
    IReadOnlyList<Guid> ItemIds,
    [property: JsonConverter(typeof(JsonStringEnumConverter))] BomKind TargetKind);

public sealed record CompleteCadPropertyWritebackRequest(Guid ResultVersionId);

public sealed record FailCadPropertyWritebackRequest(string Error, bool Conflict = false);

public sealed record ApprovalRequest(ApprovalDecision Decision, string? Comment, string? BusinessNote = null);

public sealed record ApprovalTransferRequest(string TargetUsername, string? Comment);

public sealed record AddReleaseItemCommentRequest(Guid BomItemId, string Comment);

public sealed record ApprovalTransferCandidateResponse(string Username, string DisplayName);

public sealed record MyApprovalTaskResponse(
    Guid Id,
    Guid ProjectId,
    string ProjectCode,
    string ProjectName,
    Guid ReleasePackageId,
    string ReleasePackageNumber,
    ApprovalStage Stage,
    ReleasePackageState PackageState,
    DateTimeOffset CreatedAt,
    bool CanDecide)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal string? Submitter { get; init; }
    public string? InitiatorName { get; init; }
    public string? AssignedKind { get; init; }
    public bool ElectricalApproval { get; init; }
    public bool ElectricalDrawingApproval { get; init; }
    public string? StepName { get; init; }
}

public sealed record ProjectVersionResponse(
    Guid Id,
    Guid DocumentId,
    string DrawingNumber,
    string DocumentName,
    string FileName,
    RevisionLabel Revision,
    DocumentVersionStatus Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string ChangeNote);

public sealed record DocumentPreviewSourceVersionResponse(
    Guid Id,
    long FileLength,
    string Sha256,
    DateTimeOffset CreatedAt);

public sealed record StartUploadRequest(Guid ProjectId, string FileName, long TotalLength, string Sha256,
    Guid? BatchId = null, Guid? DocumentId = null, Guid? CheckoutSessionId = null);

public sealed record CompleteUploadRequest(string RelativeTargetPath);

public sealed record DocumentVersionVerificationBatchRequest(IReadOnlyList<DocumentVersionVerificationRequest>? Documents);
