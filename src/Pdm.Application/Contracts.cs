using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record UserAccount(
    Guid Id,
    string Username,
    string DisplayName,
    string PasswordHash,
    UserRole Role,
    bool IsActive,
    long TokenVersion = 0,
    string? RoleCode = null,
    Guid? CompanyId = null,
    bool CrossCompanyView = false,
    IReadOnlyList<string>? RoleCodes = null,
    bool InitialPasswordChangeRequired = false)
{
    public bool NextLoginPasswordChangeRequired { get; init; }
    public bool RequiresPasswordChangeAtSignIn => InitialPasswordChangeRequired || NextLoginPasswordChangeRequired;

    public string EffectiveRoleCode => string.IsNullOrWhiteSpace(RoleCode) ? Role.ToString() : RoleCode;
    public IReadOnlyList<string> EffectiveRoleCodes => (RoleCodes ?? [])
        .Prepend(EffectiveRoleCode)
        .Where(code => !string.IsNullOrWhiteSpace(code))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public bool HasRole(string roleCode) => EffectiveRoleCodes.Contains(roleCode, StringComparer.OrdinalIgnoreCase);
}

public sealed record ApprovalTransferCandidate(string Username, string DisplayName);

public sealed record CreateManagedUserCommand(
    string Username,
    string DisplayName,
    string PasswordHash,
    string RoleCode,
    bool IsActive,
    Guid CompanyId = default,
    bool CrossCompanyView = false,
    IReadOnlyList<Guid>? AccessibleCompanyIds = null,
    IReadOnlyList<string>? RoleCodes = null);

public sealed record UpdateManagedUserCommand(
    string Username,
    string DisplayName,
    string RoleCode,
    bool IsActive,
    Guid CompanyId = default,
    bool CrossCompanyView = false,
    IReadOnlyList<Guid>? AccessibleCompanyIds = null,
    IReadOnlyList<string>? RoleCodes = null);

public sealed record UserCompanyScope(
    Guid UserId,
    Guid? PrimaryCompanyId,
    bool CrossCompanyView,
    IReadOnlyList<Guid> AccessibleCompanyIds);

public sealed record UserProfile(
    string Username,
    string DisplayName,
    string? Nickname,
    string Gender,
    string? Landline,
    string? MobilePhone,
    string? Email,
    string Theme = "g");

public sealed record PasswordResetTask(
    Guid Id,
    string Username,
    string DisplayName,
    DateTimeOffset RequestedAt);

public sealed record UploadSession(
    Guid Id,
    Guid ProjectId,
    string FileName,
    long TotalLength,
    int ChunkSize,
    string ExpectedSha256,
    long ReceivedLength,
    DateTimeOffset ExpiresAt,
    string? Owner = null)
{
    public ArchiveUploadContext? ArchiveContext { get; init; }
    public string? TargetRelativePath { get; init; }
    public void RequireOwner(string actor)
    {
        if (Owner is not null && !string.Equals(Owner, actor, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("只能继续本人发起的上传会话。");
    }
}

public sealed record ArchiveUploadContext(Guid BatchId, Guid DocumentId, Guid CheckoutSessionId);
public sealed record ArchiveUploadCleanup(Guid SessionId, Guid ProjectId, StoredFile File);

public sealed record StoredFile(
    string RelativePath,
    long Length,
    string Sha256,
    DateTimeOffset StoredAt);

public sealed record DocumentVersionHeader(Guid Id, Guid DocumentId, RevisionLabel Revision, DocumentVersionStatus Status,
    string CreatedBy, DateTimeOffset CreatedAt, string ChangeNote);

public sealed record DocumentVersionCommit(
    StoredFile File,
    string ChangeNote,
    IReadOnlyDictionary<string, string?> Properties,
    CadReferenceSnapshot ReferenceSnapshot,
    IReadOnlyList<BomItem> MechanicalBomSnapshot,
    IReadOnlyList<BomItem> ElectricalBomSnapshot,
    Guid? SourceVersionId = null,
    string? SourceDescription = null,
    bool IsProjectRoot = false,
    bool ForceVersion = false,
    string? DrawingNumber = null,
    string? Name = null,
    string? FileName = null)
{
    /// <summary>该次提交的性质；受控属性回写会强制记为 PropertyWriteback。</summary>
    public DocumentVersionChangeKind ChangeKind { get; init; } = DocumentVersionChangeKind.Content;
    public Guid? ExpectedVersionId { get; init; }
    public bool RequireBaseVersion { get; init; }
    public bool IsHistoricalRestore { get; init; }
    public bool KeepEditing { get; init; }
    public string? HandoffTo { get; init; }
}

public sealed record ReleasePreviewSource(
    Guid DocumentId,
    Guid SourceVersionId,
    string DrawingNumber,
    string FileName,
    DocumentKind Kind,
    string StorageRelativePath,
    long FileLength,
    string Sha256,
    string SourceSha256,
    string ExpectedFormalRevision = "",
    bool AlreadyReleased = false);

public sealed record ReleasePublication(
    string PublishedPath,
    IReadOnlyDictionary<Guid, DocumentPreviewArtifact> Previews,
    string? PreviewError = null,
    IReadOnlyDictionary<Guid, FormalDrawingSource>? FormalDrawings = null)
{
    public DateTimeOffset? PublishedAt { get; init; }
}

public sealed record PreviewPackageHeader(Guid Id, Guid ProjectId, string Number, string State, string PreviewState, int DrawingCount, DateTimeOffset CreatedAt);

public sealed record FormalDrawingSource(Guid SourceVersionId, string StorageRelativePath, long FileLength, string Sha256, string Revision, string QrContent);

public sealed record DocumentCheckInResult(
    PdmDocument Document,
    DocumentVersion? Version,
    bool VersionCreated,
    BomGenerationResult? BomUpdate = null,
    string? BomUpdateError = null)
{
    public IReadOnlyList<string> AffectedAssemblies { get; init; } = [];
    public bool BomRefreshDeferred { get; init; }
    public string? HandoffTo { get; init; }
}

public sealed record ControlledOpenFile(
    Guid DocumentId,
    Guid VersionId,
    string Revision,
    string FileName,
    string RelativePath,
    long FileLength,
    string Sha256,
    string Configuration,
    bool IsRoot)
{
    public string? DrawingVersion { get; init; }
    public NativeFileIsolation? NativeIsolation { get; init; }
    public bool IsNativeIsolated { get; init; }
}

public sealed record ControlledOpenManifest(
    Guid Id,
    Guid ProjectId,
    string ProjectCode,
    Guid RootDocumentId,
    Guid RootVersionId,
    string RootRevision,
    string RootRelativePath,
    bool ForEdit,
    IReadOnlyList<ControlledOpenFile> Files,
    IReadOnlyList<string> Warnings)
{
    public bool UsesLatestModelReferences { get; init; }
    public string? ReferenceScopeStamp { get; init; }
    public IReadOnlyList<ControlledOpenReferenceIssue> ReferenceIssues { get; init; } = [];
}

public sealed record ControlledOpenReferenceIssue(string InstancePath, string FileName, string OriginalPath, string Reason)
{
    public bool IsToolbox { get; init; }
    public Guid? OwnerDocumentId { get; init; }
}

public sealed record RegisterDocumentCommand(
    Guid ProjectId,
    string DrawingNumber,
    string Name,
    string FileName,
    DocumentKind Kind,
    Guid? FolderId = null,
    Guid? RelatedModelDocumentId = null,
    string? SourceSha256 = null,
    bool AllowDuplicateContent = false,
    string? DuplicateReason = null);

public sealed record DocumentContentFingerprint(
    PdmDocument Document,
    string SourceSha256);

public sealed record ArchiveBatchFile(Guid DocumentId, DocumentVersionCommit Commit, Guid? DrawingReviewWritebackId = null,
    bool RestoreHistoricalVersion = false, Guid? ExpectedCheckoutSessionId = null);
public sealed record ArchiveRegistrationContext(Guid BatchId, Guid SessionId, string MachineName);
public sealed record PendingArchiveDocument(Guid BatchId, PdmDocument Document, RegisterDocumentCommand Command);
public sealed record ArchiveBatchReceipt(Guid BatchId, Guid ProjectId, string Actor, string RequestHash, IReadOnlyList<DocumentCheckInResult> Results)
{
    public bool FollowupPending { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BomUpdateError { get; init; }
}
public sealed record ArchiveBatchFollowup(ArchiveBatchReceipt Receipt, IReadOnlyList<PdmDocument> PreviousDocuments)
{
    public bool HandoffsComplete { get; init; }
    public ArchiveBomUnitWait? UnitWait { get; init; }
    public ArchiveBomReleaseWait? ReleaseWait { get; init; }
    // 单图档和手动生成也复用对账队列，但不创建虚假的批量存档回执。
    public bool ReconciliationOnly { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTimeOffset? ClaimedUntil { get; init; }
    public static ArchiveBatchFollowup Create(ArchiveBatchReceipt receipt, IReadOnlyList<PdmDocument> previous) =>
        new(receipt, previous) { HandoffsComplete = !receipt.Results.Any(x => x.Document.CheckedOutBy is null && !string.IsNullOrWhiteSpace(x.HandoffTo)) };
}

public sealed record ArchiveBomReleaseWait(Guid[] PackageIds, string Message)
{
    [System.Text.Json.Serialization.JsonIgnore]
    internal BomReleaseLock? BlockingPackage { get; init; }
}

public sealed record ArchiveBomSource(BomItem[] Items, IReadOnlyDictionary<Guid, long>? Versions = null)
{
    public static IReadOnlyList<BomKind> Kinds { get; } =
        [BomKind.Standard, BomKind.NonStandard, BomKind.Unclassified, BomKind.Virtual, BomKind.ComponentDrawing];
}

// A partial release temporarily substitutes its frozen selection for the work version.
public sealed record ReleaseDraftRestore(BomVersion Expected, IReadOnlyList<BomItem> Source, BomItem[] Items, string Actor)
{
    public void Verify(ReleasePackage package, IEnumerable<BomItem> lockedRows)
    {
        if (package.ProjectId != Expected.ProjectId || Expected.State != BomVersionState.Draft
            || string.IsNullOrWhiteSpace(package.ChangeNumber) || package.ChangeNumber != Expected.ChangeNumber
            || !PdmWorkflowService.ReviewVersions(package).ContainsKey(Expected.Id))
            throw new PdmConflictException("发布草稿绑定的BOM工作版本已变化，请刷新后重试。");
        BomSummaryProjection.VerifyBatch(Source, null, lockedRows);
    }
}

public sealed record ArchiveBomDraft(BomKind Kind, BomItem[] Items, bool ClearEmptyDeclaration);

public sealed record ArchiveBomWrite(Guid SnapshotId, ArchiveBomSource Source, string Actor, IReadOnlyList<ArchiveBomDraft> Drafts)
{
    public ArchiveBatchFollowup? DeferredFollowup { get; init; }

    public void Check(Guid? currentSnapshot, IEnumerable<BomReleaseLock> active, bool unchanged)
    {
        // 审批行在同一事务内按受影响明细检查。这里仍须验证计算所依据的引用树和全部机械工作行。
        if (currentSnapshot != SnapshotId || !unchanged)
            throw new PdmConflictException("生成工作BOM期间引用或物料已更新，将按最新内容重试。");
    }
}

public sealed class ArchiveBomDeferredException(BomReleaseLock package) : PdmRuleException("机械BOM审批中，存档后续任务已延期。")
{
    public BomReleaseLock Package { get; } = package;
}

public sealed partial record BomReleaseLock(Guid ProjectId, ReleaseScope Scope, string Number, bool HasAllBomVersions)
{
    public static IReadOnlyList<ReleasePackageState> ActiveStates { get; } =
        [ReleasePackageState.ProcessReview, ReleasePackageState.Approval, ReleasePackageState.Publishing];

    public static bool HasAllVersions(Guid? standard, Guid? nonStandard, Guid? electrical) =>
        standard.HasValue && nonStandard.HasValue && electrical.HasValue && standard != nonStandard && standard != electrical && nonStandard != electrical;
}
public sealed record ArchiveBatchInput(Guid DocumentId, StoredFile File, IReadOnlyDictionary<string, string?> Properties,
    CadReferenceSnapshot Snapshot, string Comment, bool IsProjectRoot, Guid? ExpectedVersionId,
    string? DrawingNumber = null, string? Name = null, string? FileName = null, Guid? DrawingReviewWritebackId = null,
    bool KeepEditing = false, string? HandoffTo = null);

public sealed record DocumentRegistrationCandidate(
    string CandidateKey,
    string FileName,
    DocumentKind Kind,
    string SourceSha256);

public sealed record DocumentRegistrationMatch(
    string CandidateKey,
    DocumentRegistrationMatchKind MatchKind,
    Guid? ExistingDocumentId,
    Guid? ExistingProjectId,
    string? ExistingProjectCode,
    string? ExistingProjectName,
    string? ExistingDrawingNumber,
    string? ExistingFileName,
    string? ExistingRevision);

public sealed record SaveFolderPermissionCommand(
    FolderPrincipalType PrincipalType,
    string PrincipalKey,
    FolderAccess Access);

public sealed record SaveFolderTemplateNodeCommand(
    string FolderKey,
    string Name,
    int SortOrder,
    bool InheritPermissions,
    IReadOnlyList<SaveFolderPermissionCommand> Permissions);

public sealed record CreateProjectCommand(
    string Code,
    string Name,
    string Owner,
    string VaultLocation,
    string ReleaseLocation);

public sealed record CreateNumberedProjectCommand(
    Guid OrganizationId,
    string ProjectTypeCode,
    int EquipmentTypeCode,
    Guid CustomerId,
    string Name,
    string? ProjectAlias,
    DateOnly? SignedDate,
    int Quantity,
    string Owner,
    string VaultLocation,
    string ReleaseLocation,
    string BomItemCategoryCode = "0302")
{
    public ProjectApplicationApproval? ApplicationApproval { get; init; }
    public IReadOnlyList<CreateSubprojectItem> Children { get; init; } = [];
}

public sealed record CreateSubprojectCommand(
    Guid ParentProjectId,
    string Name,
    string? ProjectAlias,
    int Quantity,
    string? VaultRoot = null,
    string? ReleaseRoot = null,
    int? EquipmentTypeCode = null)
{
    public CreateSubprojectsCommand ToBatch() =>
        new(ParentProjectId, [new(Name, ProjectAlias, Quantity, EquipmentTypeCode)], VaultRoot, ReleaseRoot);
}

public sealed record CreateSubprojectItem(string Name, string? ProjectAlias, int Quantity, int? EquipmentTypeCode = null);

public sealed record CreateSubprojectsCommand(
    Guid ParentProjectId,
    IReadOnlyList<CreateSubprojectItem> Items,
    string? VaultRoot = null,
    string? ReleaseRoot = null);

public sealed record ProjectCodePreview(string ProjectCode, IReadOnlyList<string> ChildCodes);

public sealed record UpdateProjectDetailsCommand(
    Guid? OrganizationId,
    string? ProjectTypeCode,
    int? EquipmentTypeCode,
    Guid? CustomerId,
    string Name,
    string? ProjectAlias,
    DateOnly? SignedDate,
    int Quantity)
{
    public ProjectDetailsSnapshot? Expected { get; init; }
    public IReadOnlyList<ChildProjectDetailsEdit?>? Children { get; init; }
    public NewChildProjectsInEdit? NewChildren { get; init; }
}

public sealed record NewChildProjectsInEdit(IReadOnlyList<CreateSubprojectItem?>? Items, IReadOnlyList<string>? PreviewCodes);

public sealed record ProjectDetailsSnapshot(string Code, string Name, string? ProjectAlias, int Quantity, DateOnly? SignedDate)
{
    public bool Matches(Project project) =>
        Code == project.Code && Name == project.Name && (ProjectAlias ?? "") == (project.ProjectAlias ?? "")
        && Quantity == project.Quantity && SignedDate == project.SignedDate;
}

public sealed record ChildProjectDetailsEdit(
    Guid ProjectId, string Name, string? ProjectAlias, int Quantity, ProjectDetailsSnapshot? Expected);

public sealed record ProjectFamilyDetailsEdit(Project Parent, UpdateProjectDetailsCommand Details, IReadOnlyList<ChildProjectDetailsEdit> Children)
{
    public ConfirmedChildCreation? ChildCreation { get; init; }
}

public sealed record ConfirmedChildCreation(CreateSubprojectsCommand Command, IReadOnlyList<string> PreviewCodes);

public sealed record SaveProjectOrganizationCommand(
    Guid? Id,
    string Name,
    string ProjectCompanyCode,
    string ModelCompanyCode,
    bool IsActive);

public sealed record SaveOrganizationUnitCommand(
    Guid? Id,
    Guid OrganizationId,
    Guid? ParentUnitId,
    string Code,
    string Name,
    OrganizationUnitKind Kind,
    bool IsActive,
    int SortOrder,
    bool CanManufacture = false,
    bool CanArchiveStandardLibrary = false);

public sealed record SetMainProjectStaffingCommand(
    string PrimaryProjectManager,
    IReadOnlyList<string> CollaborativeProjectManagers,
    IReadOnlyList<string> DesignLeads);

public sealed record SetProjectPhaseOwnersCommand(IReadOnlyDictionary<string, string> PhaseOwners, string? Phase = null, bool ModifySelected = false);

public sealed record BomItemInput(
    int Sequence,
    string DrawingNumber,
    string Name,
    decimal Quantity,
    string Unit,
    string? Material,
    string? Specification,
    string Revision,
    bool IsComplete,
    Guid? SourceDocumentId = null,
    string? SourceConfiguration = null,
    string? Remark = null,
    string? Brand = null,
    string? SurfaceTreatment = null,
    string? Weight = null,
    bool IsPendingClassification = false,
    bool IsManualUnmatched = false,
    bool IsManuallyRetained = false,
    Guid? Id = null,
    string? SourceInstancePath = null,
    string? ParentDrawingNumber = null,
    string? HeatTreatment = null,
    Guid? EngineeringKitReferenceId = null,
    Guid? EngineeringKitId = null,
    Guid? EngineeringKitRevisionId = null,
    string? EngineeringKitCode = null,
    int? EngineeringKitVersionNumber = null,
    Guid? EngineeringKitComponentId = null,
    bool EngineeringKitComponentOptional = false,
    bool IsWearPart = false,
    string? ImpactStage = null,
    string? InventoryReplacementMaterialCode = null,
    bool IsSummaryQuantity = false,
    IReadOnlyList<Guid>? ConsolidatedSourceIds = null,
    string? InventoryReplacementOriginalMaterialCode = null);

public sealed record BomGenerationResult(
    IReadOnlyList<BomItem> StandardItems,
    IReadOnlyList<BomItem> NonStandardItems,
    IReadOnlyList<BomItem> ElectricalItems,
    IReadOnlyList<BomItem> UnclassifiedItems,
    IReadOnlyList<BomItem> VirtualItems,
    IReadOnlyList<BomItem> ComponentDrawingItems,
    int VirtualCount,
    int UnclassifiedCount,
    int PendingRemovalCount,
    int ManualUnmatchedCount,
    bool Applied)
{
    public IReadOnlyList<BomSourceQuantityDifference> QuantityDifferences { get; init; } = [];
    internal ArchiveBomReleaseWait? ReleaseWait { get; init; }
    public string? DeferredMessage => ReleaseWait?.Message;
}

public sealed record BomSourceQuantityDifference(Guid ItemId, string MaterialCode, string Name, decimal? PreviousQuantity,
    decimal SourceQuantity, decimal? ManualQuantity, decimal EffectiveQuantity, decimal? ReleasedQuantity,
    string? Decision, string? Reason, string ExpectedToken, bool CanFollow);

public sealed record ResolveBomItemCommand(string Action, BomKind? TargetKind = null, string? Reason = null, string? ExpectedToken = null);

public sealed record BatchUpdateBomItemsCommand(
    IReadOnlyList<Guid> ItemIds,
    IReadOnlyList<string> Fields,
    BomKind? TargetKind = null,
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
    string? ParentDrawingNumber = null,
    string? HeatTreatment = null,
    string? ImpactStage = null,
    bool? IsWearPart = null);

public sealed record BatchDeleteBomItemsCommand(IReadOnlyList<Guid> ItemIds, string Reason,
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record BatchRestoreBomItemsCommand(IReadOnlyList<Guid> ItemIds, string Mode = "Original",
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record PermanentlyDeleteManualBomItemsCommand(IReadOnlyList<Guid> ItemIds,
    IReadOnlyDictionary<string, string>? EditBases = null);

public sealed record SetBomReleaseExclusionCommand(
    IReadOnlyList<Guid> ItemIds,
    bool Excluded,
    string? Reason = null);

public sealed record RestoreBomItemsFromSourceCommand(IReadOnlyList<Guid> ItemIds);

public sealed record ReclassifyBomItemsFromSourceCommand(
    IReadOnlyList<Guid> ItemIds,
    BomKind TargetKind);

public sealed record BomSourceReclassificationItemPreview(
    Guid ItemId,
    BomKind CurrentKind,
    BomKind TargetKind,
    string CurrentDrawingNumber,
    string SourceDrawingNumber,
    string ResultDrawingNumber,
    string CurrentName,
    string SourceName,
    IReadOnlyList<string> ChangedFields,
    bool OfficialMaterialCodeProtected);

public sealed record BomSourceReclassificationPreview(
    BomKind TargetKind,
    int ItemCount,
    int ChangedItemCount,
    IReadOnlyList<BomSourceReclassificationItemPreview> Items);

public sealed record CrmCustomerRecord(string Code, string Name);

public sealed record CrmCustomerBatch(
    IReadOnlyList<CrmCustomerRecord> Customers,
    int SkippedCount);

public sealed record CrmIntegrationConfiguration(
    string BaseUrl,
    string Username,
    string PasswordCiphertext,
    bool AutoSyncEnabled,
    int AutoSyncIntervalMinutes,
    DateTimeOffset? LastSyncAt,
    int LastSyncCount,
    DateTimeOffset? LastAutoSyncAttemptAt,
    string? LastAutoSyncError);

public sealed record CrmIntegrationSettings(
    string BaseUrl,
    string Username,
    bool PasswordConfigured,
    bool AutoSyncEnabled,
    int AutoSyncIntervalMinutes,
    DateTimeOffset? LastSyncAt,
    int LastSyncCount,
    DateTimeOffset? LastAutoSyncAttemptAt,
    string? LastAutoSyncError);

public sealed record CrmConnectionTestResult(int CustomerCount, int SkippedCount, DateTimeOffset TestedAt);

public sealed record CrmCustomerSyncResult(
    int CustomerCount,
    int SkippedCount,
    DateTimeOffset SyncedAt,
    CrmIntegrationSettings Settings,
    IReadOnlyList<PdmCustomer> Customers);

public interface ICrmCustomerClient
{
    Task<CrmCustomerBatch> ListCustomersAsync(
        string baseUrl,
        string username,
        string password,
        CancellationToken cancellationToken);
}

public interface ICrmCredentialProtector
{
    string Protect(string password);
    string Unprotect(string ciphertext);
}

public interface IPdmRepository : IGageRecords
{
    Task<CycleTimeSchemePage> ListCycleTimeSchemesAsync(Guid companyId, Guid viewerId, CycleTimeSchemeQuery query, CancellationToken ct);
    Task<CycleTimeSchemeRecord?> FindCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, CancellationToken ct);
    Task<CycleTimeSchemeSummary> SaveCycleTimeSchemeAsync(Guid companyId, CycleTimeSchemeRecord scheme,
        DateTimeOffset? expectedSavedAt, CancellationToken ct);
    Task<int> EditCycleTimeSchemesAsync(Guid companyId, Guid actorId, CycleTimeSchemeBatch batch, DateTimeOffset savedAt, CancellationToken ct);
    Task DeleteCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, DateTimeOffset expectedSavedAt, CancellationToken ct);

    Task<IReadOnlyList<Project>> ListProjectsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<Project>> ListProjectHeadersAsync(CancellationToken ct) => ListProjectsAsync(ct);
    async Task<IReadOnlyList<Project>> ListProjectFamilyHeadersAsync(Guid rootId, CancellationToken ct) =>
        (await ListProjectHeadersAsync(ct)).Where(project => project.Id == rootId || project.RootProjectId == rootId || project.ParentProjectId == rootId).ToArray();
    Task<IReadOnlyList<Project>> ListProjectHeadersForUserAsync(string actor, UserRole role, CancellationToken ct) => ListProjectsForUserAsync(actor, role, ct);
    Task<IReadOnlyList<Project>> ListProjectsForUserAsync(string actor, UserRole role, CancellationToken cancellationToken);
    Task<IReadOnlyList<Project>> ListProjectNavigationForUserAsync(string actor, UserRole role, CancellationToken ct) => ListProjectsForUserAsync(actor, role, ct);
    async Task<Project?> FindProjectForUserAsync(Guid projectId, string actor, UserRole role, CancellationToken ct) =>
        (await ListProjectsForUserAsync(actor, role, ct)).FirstOrDefault(project => project.Id == projectId);
    Task<Project?> FindProjectAsync(Guid projectId, CancellationToken cancellationToken);
    async Task<IReadOnlyList<Project>> FindProjectsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken, bool includeStatistics = false)
    {
        var result = new List<Project>(projectIds.Count);
        foreach (var id in projectIds)
            if (await FindProjectAsync(id, cancellationToken) is Project project) result.Add(project);
        return result;
    }
    Task<ProjectContactInformation?> FindProjectContactInformationAsync(Guid projectId, CancellationToken cancellationToken) => Task.FromResult<ProjectContactInformation?>(null);
    async Task<IReadOnlyDictionary<Guid, ProjectContactInformation>> FindProjectContactsAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, ProjectContactInformation>();
        foreach (var id in projectIds)
            if (await FindProjectContactInformationAsync(id, ct) is { } info) result[id] = info;
        return result;
    }
    Task<bool> HasProjectReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken);
    Task<bool> HasProjectContentReadAccessAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken);
    Task<bool> HasChildProjectsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<Project> CreateProjectAsync(CreateProjectCommand command, string actor, CancellationToken cancellationToken);
    Task<HistoricalProjectImportResult> ImportHistoricalProjectsAsync(IReadOnlyList<Project> projects, ProjectOrganization organization, bool preview, CancellationToken cancellationToken);
    Task DeleteProjectAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ProjectNumberingOptions> GetProjectNumberingOptionsAsync(CancellationToken cancellationToken);
    async Task<IReadOnlyList<ProjectOrganization>> ListActiveProjectOrganizationsAsync(CancellationToken cancellationToken) =>
        (await GetProjectNumberingOptionsAsync(cancellationToken)).Organizations.Where(item => item.IsActive).ToArray();
    Task<ProjectNumberingOptions> AdvanceOrganizationCountersAsync(Guid organizationId, int currentProjectSequence, int currentSerialSequence, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmCustomer>> ListCustomersAsync(bool includeInactive, CancellationToken cancellationToken);
    Task<PdmCustomer?> FindCustomerAsync(Guid customerId, CancellationToken cancellationToken);
    Task<PdmCustomer> SaveCustomerAsync(Guid? customerId, string code, string name, bool isActive, CancellationToken cancellationToken);
    Task<CrmIntegrationConfiguration> GetCrmIntegrationConfigurationAsync(CancellationToken cancellationToken);
    Task<CrmIntegrationConfiguration> SaveCrmIntegrationConfigurationAsync(CrmIntegrationConfiguration configuration, string actor, CancellationToken cancellationToken);
    Task RecordCrmAutomaticSyncAttemptAsync(DateTimeOffset attemptedAt, string? error, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmCustomer>> ApplyCrmCustomerSyncAsync(IReadOnlyList<CrmCustomerRecord> customers, DateTimeOffset syncedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<EquipmentTypeDefinition>> ListEquipmentTypesAsync(bool includeInactive, CancellationToken cancellationToken);
    Task<IReadOnlyList<EquipmentTypeDefinition>> SetEquipmentTypesActiveAsync(IReadOnlyList<int> codes, bool isActive, AuditEntry audit, CancellationToken cancellationToken);
    Task<EquipmentTypeDefinition> SaveEquipmentTypeAsync(int code, string name, bool isActive, CancellationToken cancellationToken);
    Task<PdmSystemSettings> GetSystemSettingsAsync(CancellationToken cancellationToken);
    Task<ArchiveWarningPolicy> GetArchiveWarningPolicyAsync(CancellationToken cancellationToken) => Task.FromResult(new ArchiveWarningPolicy());
    Task<ArchiveWarningPolicy> SaveArchiveWarningPolicyAsync(ArchiveWarningPolicy policy, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<DocumentOperationRuleSettings> GetDocumentOperationRulesAsync(CancellationToken cancellationToken) =>
        Task.FromResult(DocumentOperationRuleSettings.Default);
    Task<DocumentOperationRuleSettings> SetDocumentOperationRuleAsync(string ruleId, bool enabled, long expectedRevision, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前存储未实现图档规则设置。");
    Task<BomEntryOptions> ReadBomEntryOptionsAsync(Guid companyId, CancellationToken ct);
    Task<BomEntryOptions> SaveBomEntryOptionsAsync(Guid companyId, BomEntryOptions options, CancellationToken ct);
    Task<PdmSystemSettings> UpdateSystemSettingsAsync(PdmSystemSettings settings, CancellationToken cancellationToken, bool preservePreviewConversion = false);
    Task<PreviewConversionSettings> UpdatePreviewConversionAsync(Func<PreviewConversionSettings, PreviewConversionSettings> update, CancellationToken cancellationToken);
    async Task SetBrowserCadArchiveEnabledAsync(bool enabled, CancellationToken ct) =>
        await UpdateSystemSettingsAsync((await GetSystemSettingsAsync(ct)) with { BrowserCadArchiveEnabled = enabled }, ct);
    Task<ProjectPermissionSettings> GetProjectPermissionSettingsAsync(CancellationToken cancellationToken);
    Task<AuthorizationSettings> GetAuthorizationSettingsAsync(CancellationToken cancellationToken);
    Task<AuthorizationSettings> SaveAuthorizationSettingsAsync(AuthorizationSettings settings, long expectedRevision, CancellationToken cancellationToken, bool updateRoles = false);
    Task<ProjectPermissionSettings> UpdateProjectPermissionSettingsAsync(ProjectPermissionSettings settings, CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, int>> GetProjectPositionUsageAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<Project> SetCustomProjectPositionsAsync(Guid projectId, IReadOnlyDictionary<string, IReadOnlyList<string>> members, string actor, CancellationToken cancellationToken) => throw new NotSupportedException();
    Task<IReadOnlyDictionary<string, string>> ApprovalDisplayNamesAsync(string[] accounts, CancellationToken ct);
    Task<IReadOnlyDictionary<string, string>> ApprovalSubmittersAsync(string[] recordIds, CancellationToken ct);
    Task<IReadOnlyList<UserAccount>> ListUsersAsync(CancellationToken cancellationToken);
    Task<UserCompanyScope?> GetUserCompanyScopeAsync(string username, CancellationToken cancellationToken);
    Task<UserCompanyScope> SetUserCompanyScopeAsync(string username, Guid companyId, bool crossCompanyView, IReadOnlyList<Guid> accessibleCompanyIds, string actor, CancellationToken cancellationToken);
    Task<RolePermissionDirectory> GetRolePermissionDirectoryAsync(CancellationToken cancellationToken);
    Task<IReadOnlySet<string>> GetRolePermissionsAsync(UserRole role, CancellationToken cancellationToken);
    Task<IReadOnlySet<string>> GetUserPermissionsAsync(string username, UserRole fallbackRole, CancellationToken cancellationToken);
    Task<bool> HasRolePermissionAsync(UserRole role, string permissionCode, CancellationToken cancellationToken);
    Task<bool> HasUserPermissionAsync(string username, UserRole fallbackRole, string permissionCode, CancellationToken cancellationToken);
    Task<RolePermissionDirectory> SetRolePermissionsAsync(string roleCode, IReadOnlyList<string> permissionCodes, CancellationToken cancellationToken);
    Task<RolePermissionDirectory> CreateRoleAsync(string name, string description, string sourceRoleCode, CancellationToken cancellationToken);
    Task<RolePermissionDirectory> DeleteRoleAsync(string roleCode, CancellationToken cancellationToken);
    Task<OrganizationDirectory> GetOrganizationDirectoryAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<CompanyBusinessDetailsStatus>> ListCompanyBusinessDetailsAsync(Guid? companyId, CancellationToken ct);
    Task<CompanyBusinessDetails> ReadCompanyBusinessDetailsAsync(Guid companyId, string kind, CancellationToken ct);
    Task<CompanyBusinessDetails> SaveCompanyBusinessDetailsAsync(Guid companyId, string kind, CompanyBusinessDetails input, CancellationToken ct);
    Task<ProjectOrganization> SaveProjectOrganizationAsync(SaveProjectOrganizationCommand command, CancellationToken cancellationToken);
    Task<OrganizationUnit> SaveOrganizationUnitAsync(SaveOrganizationUnitCommand command, CancellationToken cancellationToken);
    Task<OrganizationUnitDeletionReadiness> GetOrganizationUnitDeletionReadinessAsync(Guid unitId, Guid? companyId, CancellationToken cancellationToken);
    Task DeleteOrganizationUnitAsync(Guid unitId, Guid? companyId, string actor, CancellationToken cancellationToken);
    Task<OrganizationDirectory> SetOrganizationMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId, CancellationToken cancellationToken);
    Task<OrganizationDirectory> SetManagedMembershipsAsync(string username, IReadOnlyList<Guid> unitIds, Guid primaryUnitId,
        ManagedUserEditActor actor, CancellationToken cancellationToken);
    Task<OrganizationDirectory> SetOrganizationUnitManagersAsync(Guid unitId, string primaryManager, IReadOnlyList<string> collaborativeManagers, CancellationToken cancellationToken);
    Task<Project> UpdateProjectDetailsAsync(Guid projectId, UpdateProjectDetailsCommand command, CancellationToken cancellationToken);
    Task<Project> UpdateProjectFamilyDetailsAsync(ProjectFamilyDetailsEdit edit, string actor, CancellationToken cancellationToken);
    Task<Project> SetProjectExecutionUnitAsync(Guid projectId, Guid executionUnitId, string actor, CancellationToken cancellationToken);
    Task<Project> ClaimMainProjectAsync(Guid projectId, Guid companyId, Guid executionUnitId, string actor, CancellationToken cancellationToken);
    Task<Project> SetMainProjectStaffingAsync(Guid projectId, SetMainProjectStaffingCommand command, string actor, CancellationToken cancellationToken);
    Task<Project> SetChildProjectManagerAsync(Guid projectId, string projectManager, string actor, CancellationToken cancellationToken);
    Task<Project> SetChildProjectDesignersAsync(Guid projectId, IReadOnlyList<string> designers, string actor, CancellationToken cancellationToken);
    Task<Project> SetProjectPhaseOwnersAsync(Guid projectId, IReadOnlyDictionary<string, string> phaseOwners, string actor, CancellationToken cancellationToken, IReadOnlyCollection<string>? selectedPhases = null);
    Task<Project> CreateNumberedProjectAsync(CreateNumberedProjectCommand command, CancellationToken cancellationToken, Action<Project>? authorizeChildren = null);
    Task<string> PreviewNextProjectCodeAsync(Guid organizationId, string projectTypeCode, CancellationToken cancellationToken);
    Task<IReadOnlyList<int>> ListUsedChildProjectSequencesAsync(Guid parentProjectId, CancellationToken cancellationToken);
    Task<string> ReserveBusinessNumberAsync(string prefix, CancellationToken cancellationToken);
    Task<Project> CreateSubprojectAsync(CreateSubprojectCommand command, CancellationToken cancellationToken);
    Task<IReadOnlyList<Project>> CreateSubprojectsAsync(CreateSubprojectsCommand command, string? actor, CancellationToken cancellationToken);
    // 未实现批量只读核验的仓储仍逐个根项目走原来的初始化流程。
    async Task<(int RootCount, IReadOnlyList<Guid> PendingRootIds)> CheckProjectFolderTreesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var roots = (await ListProjectHeadersAsync(ct)).Where(item => item.ParentProjectId is null).Select(item => item.Id).ToArray();
        return (roots.Length, roots);
    }
    Task EnsureProjectFolderTreeAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectFolder>> ListProjectFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectFolder>> ListProjectGalleryFoldersAsync(Guid projectId, string actor, UserRole role, CancellationToken cancellationToken) =>
        ListProjectFoldersAsync(projectId, actor, role, cancellationToken);
    Task<IReadOnlyList<ProjectFolderTemplateNode>> ListFolderTemplateAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectFolderTemplateNode>> SaveFolderTemplateAsync(IReadOnlyList<SaveFolderTemplateNodeCommand> nodes, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectFolder>> SetProjectFolderPermissionsAsync(Guid projectId, Guid folderId, IReadOnlyList<SaveFolderPermissionCommand> permissions, string actor, UserRole role, CancellationToken cancellationToken);
    Task<ProjectFolder> CreateProjectFolderAsync(Guid projectId, Guid parentFolderId, string name, CancellationToken cancellationToken);
    Task<ProjectFolder> RenameProjectFolderAsync(Guid projectId, Guid folderId, string name, CancellationToken cancellationToken);
    Task<ProjectFolder> MoveProjectFolderAsync(Guid projectId, Guid folderId, Guid parentFolderId, CancellationToken cancellationToken);
    Task DeleteProjectFolderAsync(Guid projectId, Guid folderId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmDocument>> ListDocumentsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmDocument>> ListProjectTreeDocumentsAsync(Guid projectId, CancellationToken cancellationToken);
    async Task<(IReadOnlyList<PdmDocument> Current, IReadOnlyList<PdmDocument> Indexed)> ReadWorkspaceDocumentCandidatesAsync(
        Guid projectId, IReadOnlySet<Guid> visibleFolders, IReadOnlyCollection<Guid> referenceIds, IReadOnlyCollection<string> fileNames, CancellationToken ct)
    {
        var family = await ListProjectTreeDocumentsAsync(projectId, ct);
        var current = family.Where(item => item.ProjectId == projectId && item.FolderId is Guid folder && visibleFolders.Contains(folder))
            .OrderBy(item => item.DrawingNumber).ThenBy(item => item.Kind).ToArray();
        return (current, FilterWorkspaceDocuments(family, referenceIds.Concat(current.Select(item => item.Id)), fileNames));
    }
    async Task<IReadOnlyList<PdmDocument>> ListWorkspaceDocumentsAsync(Guid projectId, IReadOnlyCollection<Guid> documentIds,
        IReadOnlyCollection<string> fileNames, CancellationToken ct) =>
        FilterWorkspaceDocuments(await ListProjectTreeDocumentsAsync(projectId, ct), documentIds, fileNames);

    private static IReadOnlyList<PdmDocument> FilterWorkspaceDocuments(IEnumerable<PdmDocument> documents, IEnumerable<Guid> documentIds,
        IReadOnlyCollection<string> fileNames)
    {
        var ids = documentIds.ToHashSet();
        var names = fileNames.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return documents.Where(item => ids.Contains(item.Id)
            || names.Contains(item.FileName.Trim().Replace('\\', '/').Split('/')[^1])).ToArray();
    }
    async Task<IReadOnlyList<PdmDocument>> ListFolderDocumentsAsync(Guid projectId, Guid folderId, CancellationToken ct) =>
        (await ListProjectTreeDocumentsAsync(projectId, ct)).Where(item => item.FolderId == folderId).ToArray();
    async Task<IReadOnlyList<ProjectFolderDocumentCount>> ListFolderDocumentCountsAsync(Guid projectId, CancellationToken ct) =>
        (await ListProjectTreeDocumentsAsync(projectId, ct)).Where(item => item.FolderId.HasValue)
            .GroupBy(item => (FolderId: item.FolderId!.Value, item.ProjectId))
            .Select(group => new ProjectFolderDocumentCount(group.Key.FolderId, group.Key.ProjectId, group.Count())).ToArray();
    Task<IReadOnlyList<PdmDocument>> ListDeletedDocumentsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<DocumentModelDrawingRelation>> ListDocumentRelationsAsync(Guid projectId, CancellationToken cancellationToken);
    async Task<IReadOnlyList<DocumentModelDrawingRelation>> ListWorkspaceDocumentRelationsAsync(Guid projectId, IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        var ids = documentIds.ToHashSet();
        return (await ListDocumentRelationsAsync(projectId, ct)).Where(item => ids.Contains(item.ModelDocumentId) || ids.Contains(item.DrawingDocumentId)).ToArray();
    }
    Task<IReadOnlyList<DocumentWhereUsed>> ListWhereUsedAsync(Guid documentId, CancellationToken cancellationToken);
    Task<PdmDocument?> FindDocumentAsync(Guid documentId, CancellationToken cancellationToken);
    Task<PdmDocument?> FindDocumentIncludingDeletedAsync(Guid documentId, CancellationToken cancellationToken);
    Task<PdmDocument> SetDocumentDeletedAsync(Guid documentId, bool deleted, long expectedRowVersion, string actor, string? reason, DateTimeOffset now, CancellationToken cancellationToken);
    Task<int> PurgeExpiredDeletedDocumentsAsync(DateTimeOffset cutoff, DateTimeOffset purgedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<DocumentContentFingerprint>> ListDocumentContentFingerprintsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken);
    Task<PdmDocument> RegisterDocumentAsync(RegisterDocumentCommand command, string actor, CancellationToken cancellationToken);
    Task<PdmDocument> ReserveArchiveDocumentAsync(RegisterDocumentCommand command, string actor, ArchiveRegistrationContext context, CancellationToken cancellationToken);
    Task CancelArchiveRegistrationAsync(Guid batchId, string actor, Guid sessionId, CancellationToken cancellationToken);
    Task AbandonPreparedArchiveAsync(Guid batchId, Guid projectId, string actor, Guid sessionId, CancellationToken cancellationToken);
    Task<bool> HasDocumentReadAccessAsync(Guid documentId, string actor, UserRole role, CancellationToken cancellationToken);
    Task<bool> HasDocumentAccessAsync(Guid documentId, string actor, UserRole role, FolderAccess requiredAccess, CancellationToken cancellationToken);
    async Task<IReadOnlyDictionary<Guid, Guid>> GetReadableDocumentProjectsAsync(IReadOnlyCollection<Guid> documentIds,
        string actor, UserRole role, CancellationToken cancellationToken, FolderAccess requiredAccess = FolderAccess.View)
    {
        var result = new Dictionary<Guid, Guid>();
        foreach (var id in documentIds.Distinct())
        {
            if (!await HasDocumentAccessAsync(id, actor, role, requiredAccess, cancellationToken)) continue;
            var document = await FindDocumentAsync(id, cancellationToken);
            if (document is not null) result[id] = document.ProjectId;
        }
        return result;
    }
    async Task<IReadOnlyDictionary<Guid, string>> PublishedDocumentRevisionsAsync(IReadOnlyCollection<Guid> documentIds, IReadOnlyCollection<Guid> packageIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, string>();
        if (packageIds.Count == 0) return result;
        foreach (var id in documentIds)
        {
            var history = await ListDocumentVersionsAsync(id, ct);
            var latest = history.Where(v => v.Status == DocumentVersionStatus.Released && v.ReleasePackageId is Guid packageId && packageIds.Contains(packageId))
                .MaxBy(v => v.Revision.BaseRevision);
            if (latest is not null) result[id] = latest.Revision.Display;
        }
        return result;
    }
    Task<IReadOnlyList<DocumentVersion>> ListDocumentVersionsAsync(Guid documentId, CancellationToken cancellationToken, int? limit = null);
    async Task<IReadOnlyList<DocumentVersionHeader>> ListDocumentVersionHeadersAsync(
        IReadOnlyCollection<Guid> documentIds, CancellationToken cancellationToken)
    {
        var headers = new List<DocumentVersionHeader>();
        foreach (var documentId in documentIds.Distinct())
            headers.AddRange((await ListDocumentVersionsAsync(documentId, cancellationToken)).Select(version => new DocumentVersionHeader(
                version.Id, version.DocumentId, version.Revision, version.Status, version.CreatedBy, version.CreatedAt, version.ChangeNote)));
        return headers;
    }
    async Task<IReadOnlyList<BomSourceVersionProperties>> ListBomSourceVersionPropertiesAsync(IReadOnlyCollection<Guid> documentIds, CancellationToken ct)
    {
        var results = new List<BomSourceVersionProperties>();
        foreach (var id in documentIds)
            results.AddRange((await ListDocumentVersionsAsync(id, ct)).Select(BomSourceVersionProperties.From));
        return results;
    }
    Task<IReadOnlyList<DocumentVersionVerificationResult>> ListDocumentVersionVerificationsAsync(IReadOnlyList<DocumentVersionVerificationRequest> requests, CancellationToken cancellationToken);
    Task<IReadOnlyList<DocumentVersion>> ListProjectDocumentVersionsAsync(Guid projectId, CancellationToken cancellationToken);
    // 报表只读取正式图纸版本元数据；生产仓储使用批量轻量查询，不加载CAD引用和BOM快照。
    async Task<IReadOnlyList<ReportDrawingVersion>> ListReportDrawingVersionsAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        var result = new List<ReportDrawingVersion>();
        foreach (var id in projectIds)
        {
            var documents = (await ListDocumentsAsync(id, ct)).Concat(await ListDeletedDocumentsAsync(id, ct)).Where(d => d.Kind == DocumentKind.Drawing).DistinctBy(d => d.Id).ToDictionary(d => d.Id);
            var packages = (await ListReleasePackagesAsync(id, ct)).Where(p => p.PublishedAt.HasValue).ToDictionary(p => p.Id);
            foreach (var v in await ListProjectDocumentVersionsAsync(id, ct))
                if (documents.TryGetValue(v.DocumentId, out var doc) && v.Status == DocumentVersionStatus.Released && v.ReleasePackageId is Guid packageId && packages.TryGetValue(packageId, out var package))
                    result.Add(new(id, doc.Id, doc.DrawingNumber, v.Revision.Display, package.PublishedAt!.Value, package.ChangeReasonSelections));
        }
        return result;
    }

    Task<IReadOnlyList<DocumentVersion>> ListProductionDrawingVersionsAsync(Guid projectId, IReadOnlyCollection<Guid> frozenVersionIds, CancellationToken cancellationToken) =>
        ListProjectDocumentVersionsAsync(projectId, cancellationToken);
    async Task<IReadOnlyDictionary<Guid, Guid>> LatestDocumentVersionIdsAsync(Guid projectId, CancellationToken cancellationToken) =>
        (await ListProjectDocumentVersionsAsync(projectId, cancellationToken)).GroupBy(version => version.DocumentId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(version => version.CreatedAt).First().Id);
    Task<IReadOnlyList<ReleasePackage>> ListProductionDrawingPackagesAsync(Guid projectId, CancellationToken cancellationToken) =>
        ListReleasePackagesAsync(projectId, cancellationToken);
    Task<IReadOnlyList<ProductionDrawingProject>> ListProductionDrawingProjectsAsync(string actor, UserRole role, Guid? projectId, CancellationToken cancellationToken) =>
        ListProductionDrawingProjectsAsync(actor, role, cancellationToken);
    Task<IReadOnlyList<ProductionDrawingProject>> ListProductionDrawingProjectsAsync(string actor, UserRole role, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProductionDrawingItem>> ListProductionDrawingIndexAsync(string actor, UserRole role, bool includeHistory, CancellationToken cancellationToken);
    Task<ReleasePackage> UpdatePublishedDrawingDeliveryAsync(Guid releasePackageId, Guid documentId, DrawingDeliveryOverride delivery, string actor, CancellationToken cancellationToken);
    Task<DocumentVersion?> FindDocumentVersionAsync(Guid documentId, Guid versionId, CancellationToken cancellationToken);
    Task<DocumentReferenceNode?> GetReferenceTreeAsync(Guid projectId, CancellationToken cancellationToken);
    Task<CadReferenceSnapshot?> GetLatestReferenceSnapshotAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<DocumentReferenceNode>> ListNativeReferenceIndexesAsync(Guid projectId, CancellationToken cancellationToken)
        => Task.FromResult<IReadOnlyList<DocumentReferenceNode>>([]);
    Task<CadReferenceSnapshot?> GetProjectReferenceRootAsync(Guid projectId, Guid rootDocumentId, CancellationToken cancellationToken);
    Task<CadReferenceSnapshot?> FindReferenceSnapshotAsync(Guid snapshotId, CancellationToken cancellationToken);
    Task<IReadOnlyList<BomItem>> GetBomAsync(Guid projectId, BomKind kind, CancellationToken cancellationToken);
    Task<BomSetConfigurations?> FindBomSetConfigurationsAsync(Guid projectId, BomKind kind, CancellationToken ct);
    Task<IReadOnlyDictionary<Guid, int>> ReadPublishedBomSetCountsAsync(Guid projectId, BomKind kind, CancellationToken ct);
    Task SaveBomSetConfigurationsAsync(Guid projectId, BomKind kind, BomSetConfigurations settings,
        string sourceFingerprint, string actor, CancellationToken ct);
    Task<BomItem> AppendMaterialCopyAsync(BomItem copy, BomItem original, string actor, CancellationToken ct);
    Task<ArchiveBomSource> ReadArchiveBomSourceAsync(Guid projectId, CancellationToken ct);
    Task<IReadOnlyList<BomItem>> GetBomItemsForUpdateAsync(Guid projectId, BomKind kind, CancellationToken ct) => GetBomAsync(projectId, kind, ct);
    async Task<IReadOnlyList<BomHierarchyMetric>> ReadBomHierarchyMetricsAsync(IReadOnlyList<Guid> projectIds, CancellationToken ct)
    {
        var result = new List<BomHierarchyMetric>();
        var rules = (await GetSystemSettingsAsync(ct)).ValidationRules;
        foreach (var id in projectIds)
        {
            var versions = await ListBomVersionsAsync(id, null, ct);
            var releases = await ListReleasePackagesAsync(id, ct);
            foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
            {
                var items = await GetBomAsync(id, kind, ct);
                var released = versions.Where(version => version.Kind == kind && version.State == BomVersionState.Released).OrderByDescending(version => version.VersionNumber).FirstOrDefault();
                var scope = kind == BomKind.Standard ? ReleaseScope.StandardLongLead : kind == BomKind.NonStandard ? ReleaseScope.NonStandardLongLead : ReleaseScope.ElectricalLongLead;
                result.Add(BomHierarchyMetric.Count(id, kind, items, rules) with { Version = released?.Label, ReleasedAt = released?.ReleasedAt,
                    LongLeadPublishedAt = releases.Where(package => package.Scope == scope && package.State == ReleasePackageState.Published).Select(package => package.PublishedAt).Max(),
                    LongLeadPublished = releases.Any(package => package.Scope == scope && package.State == ReleasePackageState.Published) });
            }
        }
        return result;
    }
    Task SaveBomReleaseConfirmationsAsync(Guid projectId, IReadOnlyDictionary<Guid, BomReleaseConfirmation?> confirmations, CancellationToken cancellationToken)
        => throw new NotSupportedException();
    Task<IReadOnlyList<BomItem>> ReplaceBomAsync(Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, CancellationToken cancellationToken, string? expectedFingerprint = null);
    Task ApplyBomBatchAsync(Guid projectId, IReadOnlyList<BomItem> standardItems, IReadOnlyList<BomItem> nonStandardItems, IReadOnlyList<BomItem> unclassifiedItems, IReadOnlyList<BomItem> electricalItems, IReadOnlyList<BomItem> virtualItems, IReadOnlyList<BomItem> componentDrawingItems, IReadOnlyList<CadPropertyWriteback> writebacks, IReadOnlyList<AuditEntry> auditEntries, CancellationToken cancellationToken, IReadOnlySet<Guid>? explicitlyRemovedItems = null, ArchiveBomWrite? archive = null, IReadOnlySet<BomKind>? affectedKinds = null, MaterialRelationBomWrite? relationWrite = null, IReadOnlyList<BomItem>? expectedRows = null);
    Task<BomItem?> FindBomItemAsync(Guid projectId, Guid itemId, CancellationToken cancellationToken);
    Task<BomItem> UpdateBomMaterialCodeAsync(Guid projectId, Guid itemId, string materialCode, CancellationToken cancellationToken, Guid? publishingPackage = null, BomItem? expectedItem = null);
    Task<BomItem> UpdateBomReconciliationAsync(Guid projectId, Guid itemId, string? status, string? note, string? updatedBy, DateTimeOffset? updatedAt, CancellationToken cancellationToken);
    Task<CadPropertyWriteback> EnqueueCadPropertyWritebackAsync(CadPropertyWriteback request, CancellationToken cancellationToken);
    async Task EnqueueCadPropertyWritebackBatchAsync(IReadOnlyList<CadPropertyWriteback> requests, IReadOnlyList<AuditEntry> audits, CancellationToken cancellationToken)
    {
        foreach (var request in requests) await EnqueueCadPropertyWritebackAsync(request, cancellationToken);
        foreach (var audit in audits) await AppendAuditAsync(audit, cancellationToken);
    }
    Task<IReadOnlyList<CadPropertyWriteback>> ListCadPropertyWritebacksAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlyList<CadPropertyWritebackVersion>> ListCadPropertyWritebackVersionsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<CadPropertyWriteback?> FindCadPropertyWritebackAsync(Guid id, CancellationToken cancellationToken);
    Task<CadPropertyWriteback> UpdateCadPropertyWritebackAsync(Guid id, CadPropertyWritebackStatus status, Guid? resultVersionId, string? error, CancellationToken cancellationToken);
    Task<IReadOnlyList<DrawingReviewPackage>> ListDrawingReviewPackagesAsync(Guid projectId, CancellationToken cancellationToken);
    Task<IReadOnlySet<Guid>> ListActiveDrawingReviewDocumentIdsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<bool> IsDocumentUnderActiveDrawingReviewAsync(Guid documentId, CancellationToken cancellationToken);
    Task<bool> IsActiveDrawingReviewWritebackAsync(Guid documentId, Guid writebackId, CancellationToken cancellationToken);
    Task<DrawingReviewPackage?> FindDrawingReviewPackageAsync(Guid packageId, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> CreateDrawingReviewPackageAsync(DrawingReviewPackage package, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> WithdrawDrawingReviewPackageAsync(Guid packageId, string actor, DateTimeOffset withdrawnAt, string reason, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> AddDrawingReviewMarkupAsync(DrawingReviewMarkup markup, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> ResolveDrawingReviewMarkupAsync(Guid markupId, string actor, DateTimeOffset resolvedAt, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> DecideDrawingReviewTargetAsync(Guid itemId, DrawingReviewTarget target, DrawingReviewTargetState state, string reviewer, string reviewerName, DateTimeOffset reviewedAt, string? comment, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> RevokeDrawingReviewTargetAsync(Guid itemId, DrawingReviewTarget target, CancellationToken cancellationToken);
    /// <summary>退回后设计者提交了新版本：把该2D图档的审核项按最新存档版本恢复为待审核，重新进入审图节点，同单其他图档不受影响。</summary>
    Task<DrawingReviewPackage> ResubmitDrawingReviewItemAsync(Guid itemId, Guid drawingVersionId, string drawingRevision, string drawingSha256, string drawingCreatedBy, CancellationToken cancellationToken);
    /// <summary>
    /// 放弃写入审核标记：把该审核单内仍在等待或进行中的属性回写置为已作废，并把审核单直接置为已完成，
    /// 立即释放图档编辑锁（审核结论保留，只是图档属性里不再记录审核标记）。
    /// </summary>
    Task<DrawingReviewPackage> AbandonDrawingReviewWritebacksAsync(Guid packageId, string actor, string reason, DateTimeOffset completedAt, CancellationToken cancellationToken);
    /// <summary>筛选“写入审核标记”超时仍未完成的审核单，供后台自动完成。</summary>
    Task<IReadOnlyList<Guid>> ListTimedOutDrawingReviewWritebackPackageIdsAsync(DateTimeOffset requestedBefore, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> AdvanceDrawingReviewToSupervisorAsync(Guid packageId, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> DecideDrawingReviewSupervisorAsync(Guid packageId, DrawingReviewDecision decision, string reviewer, string reviewerName, DateTimeOffset reviewedAt, string? comment, CancellationToken cancellationToken);
    Task<DrawingReviewPackage> QueueDrawingReviewWritebacksAsync(Guid packageId, IReadOnlyList<DrawingReviewWritebackRequest> requests, CancellationToken cancellationToken);
    Task<DrawingReviewPackage?> RecordDrawingReviewWritebackResultAsync(Guid writebackId, Guid? resultVersionId, bool succeeded, CancellationToken cancellationToken);
    Task<IReadOnlyList<BomEmptyDeclaration>> GetBomEmptyDeclarationsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<BomEmptyDeclaration> SetBomEmptyDeclarationAsync(Guid projectId, BomKind kind, bool declaredEmpty, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<ProjectBomHeaderBinding>> ListProjectBomHeaderBindingsAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ProjectBomHeaderBinding> SaveProjectBomHeaderBindingAsync(Guid projectId, ProjectBomHeaderKind kind, Guid materialId, long expectedRowVersion, string actor, CancellationToken cancellationToken);
    Task<IReadOnlyList<BomVersion>> ListBomVersionsAsync(Guid projectId, BomKind? kind, CancellationToken cancellationToken);
    async Task<BomVersion?> FindLatestBomVersionAsync(Guid projectId, BomKind kind, BomVersionState? state, CancellationToken cancellationToken) =>
        (await ListBomVersionsAsync(projectId, kind, cancellationToken))
            .Where(version => state is null || version.State == state).MaxBy(version => version.VersionNumber);
    Task<BomVersion?> FindBomVersionAsync(Guid projectId, Guid versionId, CancellationToken cancellationToken);
    Task<BomVersion> SaveBomDraftAsync(Guid projectId, BomKind kind, IReadOnlyList<BomItem> items, string actor, CancellationToken cancellationToken);
    Task<BomVersion> UpdateBomVersionMultiplierAsync(Guid versionId, int multiplier, int expectedMultiplier, string actor, CancellationToken cancellationToken);
    Task<BomVersion> UpdateBomVersionReleaseInfoAsync(Guid versionId, Guid? baseVersionId, string changeNumber, string changeReason, string effectiveSerialFrom, string? effectiveSerialTo, IReadOnlyList<string> validationRequiredFields, CancellationToken cancellationToken);
    Task SetBomVersionStateAsync(IReadOnlyList<Guid> versionIds, BomVersionState state, string actor, DateTimeOffset? releasedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<ManufacturingBomBaseline>> ListManufacturingBomBaselinesAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ManufacturingBomBaseline> CreateManufacturingBomBaselineAsync(ManufacturingBomBaseline baseline, CancellationToken cancellationToken);
    Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAsync(Guid projectId, CancellationToken cancellationToken);
    async Task<IReadOnlyList<ReleasePackage>> ListPublishedProcurementPackagesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        var result = new List<ReleasePackage>();
        foreach (var id in projectIds.Distinct())
            result.AddRange((await ListReleasePackagesAsync(id, ct))
                .Where(p => p.State == ReleasePackageState.Published && p.PublishedAt.HasValue));
        return result;
    }
    async Task<IReadOnlyList<ReleasePackage>> ListActiveBomReviewsAsync(Guid projectId, CancellationToken ct) =>
        (await ListReleasePackagesAsync(projectId, ct)).Where(p => BomReleaseLock.ActiveStates.Contains(p.State)).ToArray();
    async Task<IReadOnlyList<BomReleaseLock>> ListActiveBomLocksAsync(Guid projectId, CancellationToken ct) =>
        (await ListReleasePackagesAsync(projectId, ct)).Where(p => BomReleaseLock.ActiveStates.Contains(p.State))
            .Select(BomReleaseLock.From).ToArray();
    async Task<IReadOnlyList<PublishedSupplementChange>> ListPublishedSupplementChangesAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct)
    {
        var result = new List<PublishedSupplementChange>();
        foreach (var id in projectIds.Distinct())
            result.AddRange((await ListReleasePackagesAsync(id, ct))
                .Where(item => item.State == ReleasePackageState.Published && ProjectReleaseChangeOverview.Categories.ContainsKey(item.Scope))
                .Select(item => new PublishedSupplementChange(item.Id, item.Scope, item.ChangeReason, item.ChangeReasonSelections)));
        return result;
    }
    async Task<IReadOnlyList<PreviewPackageHeader>> ListPreviewPackageHeadersAsync(Guid[] projectIds, CancellationToken ct)
    {
        var result = new List<PreviewPackageHeader>();
        foreach (var id in projectIds)
            result.AddRange((await ListReleasePackagesAsync(id, ct)).Where(p => ReleasePreviewPolicy.RequiresConversion(p)
                && p.State is ReleasePackageState.Published or ReleasePackageState.Publishing)
                .Select(p => new PreviewPackageHeader(p.Id, id, p.Number, p.State.ToString(), p.PreviewState.ToString(), p.DrawingDocumentCount, p.CreatedAt)));
        return result.OrderByDescending(p => p.CreatedAt).ToArray();
    }
    Task<IReadOnlyList<PendingApprovalTask>> ListPendingApprovalTasksAsync(Guid projectId, CancellationToken cancellationToken);
    Task<ILookup<Guid, PendingApprovalTask>> ListPendingApprovalTasksByProjectAsync(
        IReadOnlyCollection<Guid> projectIds, CancellationToken cancellationToken);
    Task<ReleasePackage?> FindReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken);
    Task<ReleasePackage?> FindReleasePackageByApprovalTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ReleaseItemComment>> ListReleaseItemCommentsAsync(Guid releasePackageId, CancellationToken cancellationToken);
    Task<ReleaseItemComment> AddReleaseItemCommentAsync(ReleaseItemComment comment, CancellationToken cancellationToken);
    /// <summary>
    /// 转图源清单：只包含非标件BOM中的物料（模型出STEP、其关联2D工程图出PDF）以及这些物料在引用树上的上级装配体，
    /// 标准件/外购件等其他零件不转图。
    /// </summary>
    Task<IReadOnlyList<ReleasePreviewSource>> ListReleasePreviewSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken);
    /// <summary>
    /// 发布包引用树上的全部图档（含不参与转图的标准件/外购件）：转图时作为参考文件一起送到转图电脑，SolidWorks 才能解析装配体引用。
    /// </summary>
    Task<IReadOnlyList<ReleasePreviewSource>> ListReleaseReferenceSourcesAsync(Guid releasePackageId, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmDocument>> ListCheckedOutDocumentsAsync(CancellationToken cancellationToken);
    Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken);
    Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken);
    Task<PdmDocument> CheckoutAsync(Guid documentId, string actor, Guid sessionId, string machineName, DateTimeOffset leaseExpiresAt, Guid? drawingReviewWritebackId, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> HeartbeatCheckoutSessionAsync(Guid sessionId, string actor, string machineName, IReadOnlyList<Guid> documentIds, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken);
    Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, string sha256, CancellationToken cancellationToken);
    Task<PdmDocument> CompleteEditWithoutChangesAsync(Guid documentId, string actor, Guid sessionId, string sha256, CancellationToken cancellationToken);
    Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, CancellationToken cancellationToken);
    Task<PdmDocument> DiscardCheckoutAsync(Guid documentId, string actor, Guid sessionId, CancellationToken cancellationToken);
    Task<PdmDocument> RequestCheckoutReleaseAsync(Guid documentId, string requestedBy, string reason, CancellationToken cancellationToken);
    Task<PdmDocument> ForceReleaseCheckoutAsync(Guid documentId, string releasedBy, string reason, CancellationToken cancellationToken);
    Task<PdmDocument> ForceReleaseOfflineCheckoutAsync(Guid documentId, Guid? expectedSessionId, DateTimeOffset heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken);
    Task<PdmDocument> ReclaimCheckoutAsync(Guid documentId, Guid expectedSessionId, DateTimeOffset expectedCheckoutAt, DateTimeOffset? heartbeatBefore, DateTimeOffset now, CancellationToken cancellationToken) => throw new NotSupportedException("当前仓储不支持编辑接管。");
    Task<IReadOnlyList<EditHandoff>> ListEditHandoffsAsync(CancellationToken cancellationToken) => Task.FromResult<IReadOnlyList<EditHandoff>>([]);
    Task<bool> ExpireEditHandoffAsync(EditHandoff handoff, DateTimeOffset now, CancellationToken cancellationToken) => Task.FromResult(false);
    Task<PdmDocument> CloseCheckoutAsync(Guid documentId, string actor, Guid sessionId, DateTimeOffset checkedOutAt, string sha256, bool draftPreserved, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListNotificationRecipientsAsync(string sourceKey, CancellationToken cancellationToken);
    Task<DateTimeOffset?> FindNotificationCreatedAtAsync(string recipient, string sourceKey, CancellationToken cancellationToken);
    Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, DocumentVersionCommit commit, CancellationToken cancellationToken);
    Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, CancellationToken cancellationToken);
    Task<DocumentCheckInResult> CheckInVersionAsync(Guid documentId, string actor, Guid sessionId, DocumentVersionCommit commit, Guid? drawingReviewWritebackId, CancellationToken cancellationToken);
    Task<ArchiveBatchReceipt?> FindArchiveBatchAsync(Guid batchId, CancellationToken cancellationToken);
    Task<PendingArchiveDocument?> FindPendingArchiveDocumentAsync(Guid documentId, CancellationToken cancellationToken);
    Task<IReadOnlyList<ArchiveBatchFollowup>> ListArchiveBatchFollowupsAsync(int limit, CancellationToken cancellationToken);
    Task<ArchiveBomUnitWait?> FindArchiveBomUnitWaitAsync(Guid projectId, CancellationToken ct);
    async Task<string?> FindArchiveBomWarningAsync(Guid projectId, CancellationToken ct) =>
        (await FindArchiveBomUnitWaitAsync(projectId, ct))?.Message;
    Task FinishArchiveBomFollowupsAsync(IReadOnlyList<ArchiveBatchFollowup> work, ArchiveBomUnitWait? wait, CancellationToken ct, ArchiveBomReleaseWait? releaseWait = null);
    Task MarkArchiveHandoffsCompleteAsync(Guid batchId, CancellationToken ct);
    Task CompleteArchiveBatchFollowupAsync(Guid batchId, CancellationToken cancellationToken);
    Task RegisterArchiveUploadAsync(UploadSession session, CancellationToken cancellationToken);
    Task<IReadOnlyList<ArchiveUploadCleanup>> ClaimExpiredArchiveUploadsAsync(int limit, CancellationToken cancellationToken);
    Task CompleteArchiveUploadCleanupAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<ArchiveBatchReceipt> CheckInBatchVersionsAsync(Guid batchId, string requestHash, string actor, Guid sessionId,
        IReadOnlyList<ArchiveBatchFile> files, CancellationToken cancellationToken);
    Task<DocumentVersion> PublishDocumentVersionAsync(Guid documentId, Guid sourceVersionId, Guid releasePackageId, Guid approvalTaskId, string actor, CancellationToken cancellationToken);
    Task<ReleasePackage> SaveReleasePdfTitleBlockAsync(Guid packageId, PdfTitleBlockSnapshot snapshot, CancellationToken cancellationToken);
    Task<IReadOnlyList<Guid>> ListReleasePackagesWithDrawingReworkAsync(CancellationToken cancellationToken);
    Task<ReleasePackage> SaveReleaseDrawingReviewAsync(Guid packageId, ReleaseDrawingReview review, int expectedRevision, Guid? approvalTaskId, CancellationToken cancellationToken, Guid? documentId = null);
    Task AttachWorkVersionPreviewAsync(Guid documentId, Guid versionId, DocumentPreviewArtifact preview, CancellationToken ct);
    Task<IReadOnlyList<DocumentVersion>> PublishReleasePackageVersionsAsync(
        Guid releasePackageId,
        Guid approvalTaskId,
        string actor,
        IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews,
        IReadOnlyDictionary<Guid, FormalDrawingSource> formalDrawings,
        CancellationToken cancellationToken);
    Task<ReleasePackage> CreateReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken);
    /// <summary>记录发布包的转图状态：转图与发布解耦，由后台单独重试并把结果反馈给相关人。</summary>
    Task<ReleasePackage> MarkReleasePreviewStateAsync(Guid releasePackageId, string state, string? error, int attempts, DateTimeOffset updatedAt, CancellationToken cancellationToken);
    /// <summary>列出需要继续转图的已发布包（待处理或失败且未超过重试上限）。</summary>
    Task<IReadOnlyList<ReleasePackage>> ListReleasePackagesAwaitingPreviewAsync(int maxAttempts, int limit, CancellationToken cancellationToken);
    /// <summary>恢复被服务重启/崩溃打断的发布：把停留在“发布中”的发布包标记为发布失败，让相关人员可以重新提交发布。</summary>
    Task<int> RecoverInterruptedPublishesAsync(string reason, CancellationToken cancellationToken);
    /// <summary>只重新排队本次启动前已经停留在“转换中”的已发布任务，重试沿用同一截止时刻。</summary>
    Task<int> RecoverInterruptedPreviewRunsAsync(string reason, DateTimeOffset startedBefore, CancellationToken cancellationToken);
    /// <summary>按目录键读取项目下的系统目录（不受当前账号权限过滤，供发布成品归档等系统流程使用）。</summary>
    Task<ProjectFolder?> FindProjectFolderByKeyAsync(Guid projectId, string folderKey, CancellationToken cancellationToken);
    /// <summary>列出最近发布的发布包（服务重启后用于补登记发布成品归档）。</summary>
    Task<IReadOnlyList<Guid>> ListRecentPublishedReleasePackageIdsAsync(int limit, CancellationToken cancellationToken);
    /// <summary>列出停留在“发布中”的发布包（服务重启后用于自动续跑发布）。</summary>
    Task<IReadOnlyList<Guid>> ListPublishingReleasePackageIdsAsync(int limit, CancellationToken cancellationToken);
    /// <summary>把转图结果补挂到发布包对应的正式版本上（发布时缺预览的版本后补 STEP/PDF）。</summary>
    Task<IReadOnlyList<DocumentVersion>> AttachReleasePreviewArtifactsAsync(Guid releasePackageId, IReadOnlyDictionary<Guid, DocumentPreviewArtifact> previews, CancellationToken cancellationToken);
    Task<ReleasePackage> UpdateDraftReleasePackageAsync(ReleasePackage package, CancellationToken cancellationToken);
    Task DeleteDraftReleasePackageAsync(Guid releasePackageId, CancellationToken cancellationToken,
        IReadOnlyList<ReleaseDraftRestore>? restores = null);
    Task<ReleasePackage> UpdateReleasePackageBomVersionsAsync(Guid releasePackageId, BomVersion standard, BomVersion nonStandard, BomVersion electrical, CancellationToken cancellationToken);
    Task<ReleasePackage> ApplyReleasePackageMaterialCodesAsync(Guid releasePackageId, IReadOnlyDictionary<Guid, string> materialCodes, string actor, CancellationToken cancellationToken);
    Task<ReleasePackage> SubmitReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken,
        IReadOnlyList<ApprovalTask>? electricalTasks = null, ReleasePackage? expectedPackage = null);
    Task<ReleasePackage> WithdrawReleasePackageAsync(Guid releasePackageId, string actor, CancellationToken cancellationToken);
    Task<ReleasePackage> DecideApprovalAsync(Guid taskId, string actor, ApprovalDecision decision, string? comment, bool emergencySubstitute, string? emergencyReason, CancellationToken cancellationToken, string? businessNote = null);
    Task<ReleasePackage> TransferApprovalAsync(Guid taskId, string expectedAssignee, string targetUsername, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserNotification>> ListDatedUserTodosAsync(string recipient, Guid companyId, DateOnly from, DateOnly to, CancellationToken ct);
    Task<IReadOnlyList<UserNotification>> ListProjectActivityNotificationsAsync(string recipient, DateTimeOffset since, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserNotification>> ListUserNotificationsAsync(string recipient, int take, CancellationToken cancellationToken,
        bool excludeStockAlerts = false, NotificationPopupQuery? popups = null);
    Task<IReadOnlyList<StockAlertGroup>> ListStockAlertGroupsAsync(string recipient, Guid company, int take, CancellationToken ct);
    Task<IReadOnlyList<UserNotification>> ListStockAlertsForDayAsync(string recipient, Guid company, DateOnly day, CancellationToken ct);
    Task MarkStockAlertsReadAsync(string recipient, Guid company, DateOnly day, DateTimeOffset through, string? materialKey, DateTimeOffset readAt, CancellationToken ct);
    Task<IReadOnlyList<UserNotification>> ListPendingProjectRecordTodosAsync(IReadOnlyCollection<Guid> projectIds, CancellationToken ct);
    Task CreateUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken);
    Task UpsertUserNotificationsAsync(IReadOnlyList<UserNotification> notifications, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserNotification>> ListUnreadReleaseNotificationsAsync(string? recipient, CancellationToken cancellationToken);
    Task<IReadOnlyList<UserNotification>> ListUnreadUserNotificationsAsync(string? recipient, CancellationToken cancellationToken);
    Task ResolveUserNotificationAsync(Guid notificationId, string recipient, DateTimeOffset resolvedAt, CancellationToken cancellationToken);
    Task ResolveUserNotificationsAsync(IReadOnlyList<string> sourceKeys, DateTimeOffset resolvedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> ListOpenPreviewHostAlertSourcesAsync(CancellationToken cancellationToken);
    Task MarkUserNotificationReadAsync(Guid notificationId, string recipient, DateTimeOffset readAt, CancellationToken cancellationToken);
    Task MarkAllUserNotificationsReadAsync(string recipient, DateTimeOffset readAt, CancellationToken cancellationToken);
    Task ResolveWorkHoursNotificationsAsync(string recipient, Guid companyId, DateTimeOffset readAt, CancellationToken ct);
    Task<PdmDocument> ObsoleteDocumentAsync(Guid documentId, string actor, CancellationToken cancellationToken);
    Task MarkPublishedAsync(Guid releasePackageId, string publishedPath, DateTimeOffset publishedAt, CancellationToken cancellationToken);
    Task QueueElectricalDrawingReleaseRetryAsync(Guid packageId, long rowVersion, CancellationToken ct);
    Task<ManufacturingBomBaseline> MarkPublishedWithBomBaselineAsync(ReleasePackage package, string publishedPath, DateTimeOffset publishedAt, string actor, CancellationToken cancellationToken);
    Task<ReleasePackage> ResumeFailedReleasePreviewAsync(ReleasePackage approved, DateTimeOffset queuedAt, CancellationToken cancellationToken);
    Task MarkPublishFailedAsync(Guid releasePackageId, string error, CancellationToken cancellationToken);
    Task<UserAccount?> FindUserAsync(string username, CancellationToken cancellationToken);
    Task<UserProfile?> FindUserProfileAsync(string username, CancellationToken cancellationToken);
    Task<UserProfile> UpdateUserProfileAsync(string username, string? nickname, string gender, string? landline, string? mobilePhone, string? email, string? theme, CancellationToken cancellationToken);
    Task<UserAccount> UpdateUserPasswordAsync(UserAccount account, string passwordHash, CancellationToken cancellationToken);
    Task<bool> CompleteInitialPasswordChangeAsync(Guid userId, long expectedTokenVersion, string passwordHash, CancellationToken cancellationToken);
    Task<CompanyPasswordChangeSchedule> GetCompanyPasswordChangeScheduleAsync(Guid companyId, CancellationToken ct);
    Task<CompanyPasswordChangeSchedule> SetCompanyPasswordChangeScheduleAsync(Guid companyId, string actor, bool enabled, long expectedVersion, CancellationToken ct);
    Task<UserAccount> ResetManagedPasswordAsync(string username, string passwordHash, ManagedUserEditActor actor, CancellationToken cancellationToken);
    Task CreatePasswordResetRequestAsync(UserAccount user, DateTimeOffset requestedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<PasswordResetTask>> ListPasswordResetTasksAsync(CancellationToken cancellationToken);
    Task CompletePasswordResetTaskAsync(Guid taskId, string passwordHash, string actor, DateTimeOffset completedAt, CancellationToken cancellationToken);
    Task<int> CountUsersAsync(CancellationToken cancellationToken);
    Task CreateUserAsync(UserAccount user, CancellationToken cancellationToken);
    Task CreateManagedAccountAsync(UserAccount user, ManagedUserEditActor actor, CancellationToken cancellationToken);
    Task<UserAccount> UpdateUserAsync(string username, string displayName, UserRole role, string roleCode, IReadOnlyList<string> roleCodes, bool isActive, CancellationToken cancellationToken, ManagedUserEditActor? editActor = null);
    Task<IReadOnlyDictionary<string, UserDeletionReadiness>> GetUserDeletionReadinessAsync(IReadOnlyList<UserAccount> candidates,
        bool canClearMemberships, bool checkMembershipReferences, CancellationToken cancellationToken);
    Task<UserAccount> DeactivateManagedUserAsync(string username, string actor, Guid? companyId, CancellationToken cancellationToken);
    Task DeleteUnreferencedUserAsync(string username, string actor, Guid? companyId, CancellationToken cancellationToken,
        IReadOnlyList<Guid>? confirmedUnitIds = null);
    Task AppendAuditAsync(AuditEntry entry, CancellationToken cancellationToken);
    Task<bool> MatchesProjectManagerNoteAsync(Guid noteId, Guid projectId, string actor, string content, CancellationToken ct);
    Task<DateTimeOffset> SaveLinkedProjectTodoAsync(AuditEntry audit, IReadOnlyList<UserNotification> notifications, CancellationToken ct);
    Task<IReadOnlyList<AuditEntry>> ListAuditAsync(string actor, UserRole role, int take, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEntry>> ListStandardStructureReferenceAuditsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEntry>> ListProjectAuditAsync(Guid projectId, int take, CancellationToken cancellationToken);
    Task<IReadOnlyList<AuditEntry>> ListProjectRecordAuditAsync(Guid projectId, int take, CancellationToken ct) => ListProjectAuditAsync(projectId, take, ct);
    async Task<IReadOnlyList<AuditEntry>> ListProjectOverviewRecordsAsync(IReadOnlyList<Guid> projectIds, int take, CancellationToken ct)
    {
        var ids = projectIds.Select(id => id.ToString()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var records = new List<AuditEntry>();
        foreach (var id in projectIds.Distinct()) records.AddRange(await ListProjectAuditAsync(id, take, ct));
        return records.Where(entry => ids.Contains(entry.EntityId) && entry.Action is "project.manager-note" or "project.todo.create")
            .DistinctBy(entry => entry.Id).OrderByDescending(entry => entry.OccurredAt).ToArray();
    }
}

public interface IFileStorage
{
    Task<UploadSession> StartArchiveUploadAsync(Guid projectId, string fileName, long totalLength, string expectedSha256,
        string owner, ArchiveUploadContext context, CancellationToken cancellationToken) => throw new NotSupportedException("当前存储不支持整批暂存，请升级服务器。");
    Task CleanupExpiredArchiveUploadsAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    Task<UploadSession> StartUploadAsync(Guid projectId, string fileName, long totalLength, string expectedSha256, CancellationToken cancellationToken, string? owner = null);
    Task<UploadSession> GetUploadSessionAsync(Guid sessionId, CancellationToken cancellationToken);
    Task<UploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, CancellationToken cancellationToken);
    Task<StoredFile> CompleteUploadAsync(Guid sessionId, string relativeTargetPath, CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(string absolutePath, CancellationToken cancellationToken);
    Task<bool> IsAvailableAsync(string location, CancellationToken cancellationToken);
    Task ValidateStoredFileMetadataAsync(Project project, StoredFile file, CancellationToken cancellationToken) =>
        VerifyStoredFileAsync(project, file, cancellationToken);
    Task VerifyStoredFileAsync(Project project, StoredFile file, CancellationToken cancellationToken);
    Task VerifyVersionReadAsync(Project project, StoredFile file, CancellationToken cancellationToken) =>
        VerifyStoredFileAsync(project, file, cancellationToken);
    Task<StoredFile> CopyVersionAsync(Project project, StoredFile source, string relativeTargetPath, CancellationToken cancellationToken);
    Task<StoredFile> CopyVersionAsync(Project sourceProject, Project targetProject, StoredFile source, string relativeTargetPath, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前文件存储不支持跨项目复制版本。");
    /// <summary>
    /// 校验发布预览文件（转图生成的 STEP/PDF，存放在 .release-previews 只读目录）：按长度和 SHA-256 校验。
    /// </summary>
    Task VerifyPreviewFileAsync(Project project, DocumentPreviewArtifact preview, CancellationToken cancellationToken) =>
        throw new NotSupportedException("当前文件存储不支持校验发布预览文件。");
}

public interface IReleasePackagePublisher
{
    Task PrepareAsync(ReleasePackage package, Project project, CancellationToken cancellationToken);
    Task DiscardDraftAsync(ReleasePackage package, Project project, CancellationToken cancellationToken) => Task.CompletedTask;
    Task ValidateAsync(ReleasePackage package, Project project, CancellationToken cancellationToken);
    Task<ReleasePublication> PublishAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> previewSources,
        CancellationToken cancellationToken);
}

public interface IServerPreviewConverter
{
    /// <summary>仅转换审批预览；不填写正式签字、不盖发布标识、不回写原图。</summary>
    Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateReviewAsync(ReleasePackage package, Project project,
        IReadOnlyList<ReleasePreviewSource> sources, string directory, CancellationToken ct) =>
        throw new PdmRuleException("当前转图服务不支持审核预览，请联系管理员更新服务。");
    Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> StampCachedAsync(ReleasePackage package, Project project,
        IReadOnlyList<ReleasePreviewSource> sources, string directory, CancellationToken ct) =>
        throw new PdmRuleException("此转换程序不支持单独重试标识。");
    Task<IReadOnlyDictionary<Guid, FormalDrawingSource>> FinalizeDrawingsAsync(
        ReleasePackage package, Project project, IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory, CancellationToken cancellationToken) =>
        sources.Any(source => source.Kind == DocumentKind.Drawing)
            ? throw new PdmRuleException("无法核对审批冻结工程图的来源，已停止图纸发布。")
            : Task.FromResult<IReadOnlyDictionary<Guid, FormalDrawingSource>>(new Dictionary<Guid, FormalDrawingSource>());
    Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory,
        CancellationToken cancellationToken);
    /// <summary>
    /// 转图：<paramref name="keepExistingPreviews"/> 为 true 时保留该发布包已有的预览文件（单项重试用），
    /// 否则按整批转换先清空旧预览。
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DocumentPreviewArtifact>> GenerateAsync(
        ReleasePackage package,
        Project project,
        IReadOnlyList<ReleasePreviewSource> sources,
        string stagingDirectory,
        CancellationToken cancellationToken,
        bool keepExistingPreviews) =>
        GenerateAsync(package, project, sources, stagingDirectory, cancellationToken);
}

public interface IPasswordService
{
    string Hash(string password);
    bool Verify(string password, string passwordHash);
}

public interface ITokenIssuer
{
    string Issue(UserAccount account, TimeSpan lifetime, string? sessionId = null);
}

public sealed class ReleaseConversionPendingException(string message, Exception innerException) : Exception(message, innerException);

public class PdmRuleException(string message) : InvalidOperationException(message);
public sealed class PdmReferenceVersionConfirmationException(string message) : PdmRuleException(message);

public sealed class U9MaterialCodeConflictException(string materialCode)
    : PdmRuleException($"U9C已存在料号 {materialCode}，需要按最新分类流水重新分配。")
{
    public string MaterialCode { get; } = materialCode;
}

public sealed class UploadStagingException(string message, Exception innerException) : IOException(message, innerException);

public sealed class PdmNotFoundException(string message) : KeyNotFoundException(message);

public sealed class PdmConflictException(string message) : InvalidOperationException(message);
