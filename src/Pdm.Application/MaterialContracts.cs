using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record SaveMaterialCommand(
    string? MaterialCode,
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
    long? ExpectedRowVersion = null,
    string? CategoryCode = null,
    string? PurchaseLink = null,
    string? SelectionAdvice = null,
    decimal? ReferencePrice = null,
    string? Model3DLink = null,
    string? DocumentLink = null,
    bool IsRecommended = false);

public sealed record MaterialImportRowCommand(
    int RowNumber,
    string CategoryCode,
    string Name,
    string UnitCode,
    string Specification,
    string? Material = null,
    string? Brand = null,
    string? SurfaceTreatment = null,
    decimal? Weight = null,
    string? WeightUnit = null,
    string? Remark = null,
    string? PurchaseLink = null,
    string? SelectionAdvice = null,
    decimal? ReferencePrice = null,
    string? Model3DLink = null,
    string? DocumentLink = null,
    bool IsRecommended = false);

public sealed record MaterialImportRowPreview(
    int RowNumber,
    string CategoryCode,
    string Name,
    string UnitCode,
    string Specification,
    IReadOnlyList<string> Errors);

public sealed record MaterialImportPreview(
    int TotalCount,
    int ValidCount,
    int ErrorCount,
    IReadOnlyList<MaterialImportRowPreview> Rows);

public sealed record MaterialImportResult(
    int ImportedCount,
    IReadOnlyList<PdmMaterial> Materials,
    IReadOnlyList<MaterialSyncTask> Tasks);

public sealed record MaterialCreation(PdmMaterial Material, MaterialCategory Category);

public sealed record CreateMaterialFromBomCommand(Guid ProjectId, Guid BomItemId);

public sealed record SaveMaterialCategoryRuleCommand(
    MaterialKind PdmKind,
    string U9CategoryCode,
    string U9CategoryName,
    MaterialSupplyMode DefaultSupplyMode,
    bool IsEnabled);

public sealed record SaveMaterialCategoryCommand(
    string Code,
    string Name,
    string? ParentCode,
    string? U9CategoryId,
    MaterialKind? PdmKind,
    MaterialSupplyMode DefaultSupplyMode,
    bool AllowCreate,
    bool IsVisible,
    bool IsActive,
    string? NumberPrefix,
    int SequenceLength,
    string? CounterScope,
    int SortOrder,
    long? ExpectedRowVersion = null);

public sealed record CalibrateMaterialCategoryCounterCommand(string LastMaterialCode);

public sealed record MaterialNumberingSettings(long StartSequence, int SequenceLength = 7);

public sealed record MaterialApprovalRule(
    string CategoryCode,
    bool RequiresApproval);

public sealed record MaterialDuplicateRule(
    string CategoryCode,
    IReadOnlyList<string> Fields);

public sealed record MaterialPage(
    IReadOnlyList<PdmMaterial> Items,
    int Total,
    int Page,
    int PageSize,
    IReadOnlyList<string>? BrandOptions = null);

public sealed record MaterialPickerFilter(MaterialKind? BomKind)
{
    public bool MatchesBrand(string? brand, string? filter) =>
        string.IsNullOrEmpty(filter) || (BomKind.HasValue
            ? brand?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true
            : string.Equals(brand, filter, StringComparison.OrdinalIgnoreCase));

    public static string[] SortBrandOptions(IEnumerable<string?> brands) => brands
        .Where(brand => !string.IsNullOrWhiteSpace(brand))
        .Select(brand => brand!.Trim())
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), true))
        .ToArray();
}

public sealed record LinkBomMaterialCommand(Guid ProjectId, Guid BomItemId, Guid MaterialId, bool RequireMatchingCode = false);

public sealed record ResolveMaterialCodesCommand(Guid ProjectId, IReadOnlyList<Guid> BomItemIds);

public sealed record ApplyMaterialCodesCommand(Guid ProjectId, IReadOnlyList<Guid> BomItemIds);

public sealed record UpdateU9MaterialIntegrationCommand(
    string BaseUrl,
    string EnterpriseCode,
    string OrganizationCode,
    string UserCode,
    string ClientId,
    string? ClientSecret,
    string ItemCreatePath,
    string ItemQueryPath,
    bool WriteEnabled,
    string? ItemModifyPath = null,
    string? ItemDeletePath = null,
    IReadOnlyDictionary<string, string>? UnitCodeMappings = null,
    string? CustomerQueryPath = null,
    string? BomCreatePath = null,
    string? BomQueryPath = null,
    string? BomModifyPath = null,
    string? BomDeletePath = null,
    string? BomBatchUnapprovePath = null,
    string? BomBipQueryPagePath = null);

public sealed record U9AuthenticationRequest(
    string BaseUrl,
    string EnterpriseCode,
    string OrganizationCode,
    string UserCode,
    string ClientId,
    string ClientSecret);

public sealed record U9AuthenticationResult(string Token);

public sealed record U9BusinessRowResult(
    bool IsSuccess,
    string? ErrorMessage,
    string? U9ItemId,
    string? U9ItemCode);

public sealed record U9BusinessBatchResult(
    int ResponseCode,
    string? ResponseMessage,
    IReadOnlyList<U9BusinessRowResult> Rows);

public sealed record U9ItemReference(
    string? U9ItemId,
    string? U9ItemCode,
    string? U9ItemName = null,
    string? U9Specification = null,
    string? U9CategoryCode = null,
    string? U9CategoryName = null,
    string? U9UnitCode = null,
    int? U9ItemFormAttribute = null,
    string? U9Brand = null,
    string? U9Description = null,
    string? U9Material = null,
    string? U9SurfaceTreatment = null,
    decimal? U9Weight = null,
    string? U9WeightUnitCode = null,
    string? U9PurchaseLink = null)
{
    public IReadOnlyDictionary<string, string?> CreationAttributes { get; init; } = new Dictionary<string, string?>();
    public U9ItemStockPlan? StockPlan { get; init; }
}

public sealed record U9ItemStockPlan(string? OrganizationCode, bool? IsEffective, decimal? SafetyStockQuantity,
    decimal? ReorderQuantity, string? UnitCode, string? UnitName);

public sealed record U9ItemQueryResult(
    int ResponseCode,
    string? ResponseMessage,
    IReadOnlyList<U9ItemReference> Items);

public sealed record MaterialRemovalReadiness(
    Guid MaterialId,
    string MaterialCode,
    int PdmReferenceCount,
    bool IsPdmMaster,
    bool LocalDeletePreconditionsPassed,
    bool U9ReferenceCheckAvailable,
    bool SynchronizedDeleteAvailable,
    string Decision);

public sealed record U9UomReference(string? U9UomId, string? U9UomCode);

public sealed record U9UomQueryResult(
    int ResponseCode,
    string? ResponseMessage,
    IReadOnlyList<U9UomReference> Units);

public sealed record U9CustomerReference(string Code, string Name);

public sealed record U9CustomerQueryResult(
    int ResponseCode,
    string? ResponseMessage,
    IReadOnlyList<U9CustomerReference> Customers,
    int RawCount,
    int? TotalCount = null);

public sealed record U9MaterialCodePage(int ResponseCode, string? ResponseMessage, IReadOnlyList<string> Codes,
    int? TotalCount = null, IReadOnlyDictionary<string,string>? Versions = null);

public sealed record U9MissingCheck(string Category, DateTimeOffset Since, IReadOnlyCollection<string> Codes);
public sealed record U9SyncMarker(string Code, string Version, bool Conflict);
public sealed record U9SyncEntry(string Code, string? Version, PdmMaterial? Material, string? Issue);
public sealed record U9SyncBatch(string Category, string Scope, Guid Cycle, Guid RunId, IReadOnlyList<U9SyncEntry> Entries,
    IReadOnlyList<MaterialStockPlan> Plans);
public sealed record U9BatchResult(int Created, int Updated, int Conflicts);
public sealed record U9MaterialDifference(string Category, string Code, string Issue, string? Details, DateTimeOffset? CheckedAt);

public sealed record U9MaterialSampleItem(
    string U9ItemId,
    string MaterialCode,
    string Name,
    string CategoryCode,
    string CategoryName,
    MaterialKind Kind,
    MaterialSupplyMode SupplyMode,
    string UnitCode,
    string? Specification,
    string? Brand,
    string? Material,
    string? SurfaceTreatment,
    string? Remark,
    decimal? Weight,
    string? WeightUnit,
    string? PurchaseLink,
    bool ExistsInPdm,
    bool CanImport,
    string Decision)
{
    public bool? IsEffective { get; init; }
}

public sealed record U9MaterialSamplePreview(
    IReadOnlyList<string> CategoryCodes,
    int LimitPerCategory,
    IReadOnlyList<U9MaterialSampleItem> Items,
    DateTimeOffset QueriedAt);

public sealed record U9MaterialSampleImportResult(
    U9MaterialSamplePreview Preview,
    int CreatedCount,
    int RefreshedCount,
    int SkippedCount,
    IReadOnlyList<PdmMaterial> Materials,
    DateTimeOffset ImportedAt);

public sealed record MaterialSyncExecutionResult(
    PdmMaterial Material,
    MaterialSyncTask Task,
    bool Created,
    bool AlreadyExisted,
    bool Updated = false);

public static class U9MaterialContract
{
    public static bool? EffectiveState(U9ItemReference item)
    {
        var value = item.CreationAttributes.GetValueOrDefault("Effective.IsEffective")?.Trim();
        return bool.TryParse(value, out var state) ? state : value == "1" ? true : value == "0" ? false : item.StockPlan?.IsEffective;
    }
    public const string CreatePath = "/webapi/ItemMaster/Create";
    public const string QueryPath = "/webapi/ItemMaster/Query";
    public const string ModifyPath = "/webapi/ItemMaster/Modify";
    public const string DeletePath = "/webapi/ItemMaster/Delete";
    public const string InventoryQueryPath = "/webapi/Invtrans/QueryQohAndAvailable";
    public const string UomQueryPath = "/webapi/UOM/Query";
    public const string CustomerReferencePath = "/webapi/GetCommonReference/Create";
    public const string PurchaseLinkPublicSegment = "PubDescSeg1";
    public const string BrandPublicSegment = "PubDescSeg3";
    public const string MaterialPrivateSegment = "PrivateDescSeg2";
    public const string SurfaceTreatmentPrivateSegment = "PrivateDescSeg3";
}

public sealed record U9ConnectionTestResult(
    string BaseUrl,
    string EnterpriseCode,
    string OrganizationCode,
    string UserCode,
    string ClientId,
    DateTimeOffset TestedAt);

public sealed record U9BomHeaderReferences(IReadOnlyList<string> References);

// 部署级只读保护不改变企业接口配置，也不能用来绕过发布所需的 U9C 回执。
public sealed record U9RuntimePolicy(bool ReadOnly)
{
    public const string PausedMessage = "当前环境已暂停 U9C 写入和 BOM 自动重试，仅允许查询。";
}

public interface IU9OpenApiClient
{
    bool WritesPaused => false;
    // itemId 为空只表示按料号查询未命中，须再次核对指定组织，不能据此认定没有引用。
    Task<U9BomHeaderReferences> QueryBomHeaderReferencesAsync(string baseUrl, string token, string organizationCode,
        string itemCode, string? itemId, CancellationToken ct, string? mappedItemId = null) =>
        throw new PdmRuleException("当前接口不支持核对 U9C 料品和引用，已阻止删除。");
    Task<HistoricalBomSnapshot> ReadHistoricalHeadersAsync(U9AuthenticationRequest auth, IReadOnlyList<string> projects, CancellationToken ct)
        => throw new NotSupportedException();
    async Task<IReadOnlyList<U9ItemReference>> ReadHistoricalHeaderItemsAsync(U9AuthenticationRequest auth,
        IReadOnlyList<string> projects, CancellationToken ct) =>
        (await ReadHistoricalHeadersAsync(auth, projects, ct)).Items;
    Task<IReadOnlyList<PurchaseAnalysisLine>> QueryPurchaseAnalysisAsync(U9AuthenticationRequest authentication, DateOnly from, DateOnly through, CancellationToken ct) => throw new NotSupportedException();
    Task<IReadOnlyList<SparePurchasePrice>> QuerySparePurchasePricesAsync(string baseUrl, string token,
        string organizationCode, IReadOnlyList<string> materialCodes, DateTimeOffset synchronizedAt, CancellationToken ct) =>
        throw new NotSupportedException();
    Task<IReadOnlyList<SparePurchasePrice>> QueryPurchaseCostsAsync(U9AuthenticationRequest authentication, string currency,
        IReadOnlyList<string> materialCodes, int batchSize, DateTimeOffset synchronizedAt,
        Func<int, int, CancellationToken, Task> progress, CancellationToken ct) => throw new NotSupportedException();
    Task<IReadOnlyList<StockedPurchaseLine>?> QueryStockedPurchasesAsync(string baseUrl, string token, string organizationCode,
        IReadOnlyList<string> materialCodes, DateOnly from, DateOnly through, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<StockedPurchaseLine>?>(null);
    Task<IReadOnlyList<MaterialStockPlan>?> QueryStockPlansAsync(string baseUrl, string token, string enterpriseCode,
        string organizationCode, DateTimeOffset syncedAt, CancellationToken cancellationToken, IReadOnlyList<string>? materialCodes = null) =>
        Task.FromResult<IReadOnlyList<MaterialStockPlan>?>(null);
    Task<U9AuthenticationResult> AuthenticateAsync(U9AuthenticationRequest request, CancellationToken cancellationToken);
    Task<U9BusinessBatchResult> PostBatchAsync(
        string baseUrl,
        string path,
        string token,
        string payloadJson,
        CancellationToken cancellationToken);
    Task<U9ItemQueryResult> QueryItemsAsync(
        string baseUrl,
        string path,
        string token,
        string payloadJson,
        CancellationToken cancellationToken);
    Task<U9UomQueryResult> QueryUomsAsync(
        string baseUrl,
        string token,
        string payloadJson,
        CancellationToken cancellationToken);
    Task<U9MaterialCodePage> QueryCategoryMaterialCodesAsync(string baseUrl, string token,
        string organizationCode, string categoryCode, int pageOffset, int pageSize, CancellationToken cancellationToken) =>
        throw new PdmRuleException("当前 U9C 客户端未提供按组织和分类读取料号的接口。");

    Task<U9CustomerQueryResult> QueryCustomerReferencesAsync(
        string baseUrl,
        string path,
        string token,
        string payloadJson,
        CancellationToken cancellationToken);
}

/// <summary>终审事务中需要复核并回填的来源行。内存实现与项目仓库共用同一把项目锁。</summary>
public sealed record BomMaterialCodeWriteback(BomItem Item, IPdmRepository Projects)
{
    public void Validate(MaterialCodeApplicationStatus status, Guid? materialId, string? code)
    {
        if (status != MaterialCodeApplicationStatus.Approved || materialId is null || string.IsNullOrWhiteSpace(code)
            || Item.Kind is not (BomKind.Standard or BomKind.Electrical) || Item.EngineeringKitReferenceId.HasValue
            || BomMaterialCodeApplicationRules.IsRemoved(Item) || Item.IsPendingRemoval)
            throw new PdmRuleException("料号申请的来源行不可回填，请刷新后核对。");
    }
}

public interface IMaterialRepository
{
    Task<MaterialAttachment> EnableMaterialAttachmentAsync(Guid materialId, Guid attachmentId, Guid? expectedEnabledId, string actor, DateTimeOffset at, CancellationToken cancellationToken);
    Task SaveStockPlansAsync(IReadOnlyList<MaterialStockPlan> plans, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialStockPlan>> ListStockedMaterialPlansAsync(string enterpriseCode, string organizationCode, CancellationToken cancellationToken);
    Task<IReadOnlyList<BomHeaderMaterialLink>> ListBomHeaderMaterialLinksAsync(CancellationToken cancellationToken);
    async Task<IReadOnlyList<BomHeaderMaterialLink>> FindBomHeaderMaterialLinksAsync(Guid[] ids, CancellationToken ct)
    {
        if (ids.Length == 0) return [];
        var requested = ids.ToHashSet();
        return (await ListBomHeaderMaterialLinksAsync(ct)).Where(link => requested.Contains(link.MaterialId)).ToArray();
    }
    Task<IReadOnlyList<string>> ListMaterialBrandsAsync(string? query, CancellationToken cancellationToken);

    Task<IReadOnlyList<PdmMaterial>> ListMaterialsAsync(string? query, string? categoryCode, bool includeArchived, int limit, CancellationToken cancellationToken);
    Task<MaterialPage> ListMaterialPageAsync(string? query, string? categoryCode, string? brand, bool includeArchived, int page, int pageSize, CancellationToken cancellationToken, string? createdAtOrder = null, bool ordinaryOnly = false, string? sortBy = null, string? sortOrder = null, MaterialPickerFilter? picker = null);
    Task<IReadOnlyList<PdmMaterial>> ListPendingMasterMaterialsAsync(CancellationToken cancellationToken);
    Task<PdmMaterial?> FindMaterialAsync(Guid materialId, CancellationToken cancellationToken);
    async Task<IReadOnlyList<PdmMaterial>> FindMaterialsByIdsAsync(IReadOnlyList<Guid> materialIds, CancellationToken cancellationToken)
    {
        var result = new List<PdmMaterial>();
        foreach (var id in materialIds.Distinct())
            if (await FindMaterialAsync(id, cancellationToken) is { } material) result.Add(material);
        return result;
    }
    Task<PdmMaterial?> FindMaterialByCodeAsync(string materialCode, CancellationToken cancellationToken);
    Task<IReadOnlyList<string>> FindUnconfirmedApplicationCodesAsync(IReadOnlyList<string> codes, CancellationToken ct);
    Task<IReadOnlyList<PdmMaterial>> FindMaterialsByCodesAsync(IReadOnlyList<string> materialCodes, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmMaterial>> FindMaterialsByDuplicateFieldsAsync(string? name, string? specification, string? brand, IReadOnlyList<string> fields, CancellationToken cancellationToken);
    Task<PdmMaterial?> FindMaterialBySourceBomItemAsync(Guid bomItemId, CancellationToken cancellationToken);
    Task<Guid?> FindMaterialSourceProjectAsync(Guid bomItemId, CancellationToken cancellationToken)
        => Task.FromResult<Guid?>(null);
    Task<bool> HasReleaseMaterialSyncEvidenceAsync(Guid packageId, Guid materialId, DateTimeOffset approvedAt,
        DateTimeOffset taskCreatedAt, CancellationToken cancellationToken) => Task.FromResult(false);
    async Task<IReadOnlyDictionary<Guid, string>> FindMaterialCodesBySourceBomItemsAsync(IReadOnlyList<Guid> bomItemIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var id in bomItemIds.Distinct())
            if (await FindMaterialBySourceBomItemAsync(id, cancellationToken) is { } material)
                result[id] = material.U9ItemCode ?? material.MaterialCode;
        return result;
    }
    Task<IReadOnlyList<MaterialAttachment>> ListMaterialAttachmentsAsync(Guid materialId, MaterialAttachmentKind? kind, CancellationToken cancellationToken);
    Task<MaterialAttachment?> FindMaterialAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken);
    async Task<IReadOnlyList<MaterialAttachment>> FindMaterialAttachmentsByIdsAsync(IReadOnlyList<Guid> attachmentIds, CancellationToken cancellationToken)
    {
        var result = new List<MaterialAttachment>();
        foreach (var id in attachmentIds.Distinct())
            if (await FindMaterialAttachmentAsync(id, cancellationToken) is { } attachment) result.Add(attachment);
        return result;
    }
    Task<MaterialAttachment> CreateMaterialAttachmentAsync(MaterialAttachment attachment, CancellationToken cancellationToken);
    Task<bool> DeleteMaterialAttachmentAsync(Guid materialId, Guid attachmentId, CancellationToken cancellationToken);
    Task<PdmMaterial> ReplaceMaterialImagesAsync(PdmMaterial material, IReadOnlyList<Guid> attachmentIds, long expectedRowVersion, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByNameAsync(string name, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsBySpecificationAsync(string specification, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByBrandAndSpecificationAsync(string brand, string specification, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialCodeApplication>> ListMaterialCodeApplicationsAsync(Guid? projectId, MaterialCodeApplicationStatus? status, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialCodeApplication>> ListApprovedMaterialCodeApplicationsForMaterialAsync(Guid materialId, CancellationToken cancellationToken);
    Task<MaterialCodeApplication?> FindMaterialCodeApplicationAsync(Guid applicationId, CancellationToken cancellationToken);
    Task<MaterialCodeApplication?> FindPendingMaterialCodeApplicationByBomItemAsync(Guid bomItemId, CancellationToken cancellationToken);
    Task<MaterialCodeApplication> CreateMaterialCodeApplicationAsync(MaterialCodeApplication application, CancellationToken cancellationToken);
    Task<MaterialCodeApplication> DecideMaterialCodeApplicationAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApplicationStatus status, string actor, string? comment, Guid? materialId, string? materialCode, DateTimeOffset decidedAt, CancellationToken cancellationToken, MaterialCodeApprovalSnapshot? approvalWorkflow = null, BomMaterialCodeWriteback? writeback = null);
    Task<MaterialCodeApplication> AdvanceMaterialCodeApprovalAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApprovalSnapshot approvalWorkflow, CancellationToken cancellationToken);
    Task RecordMaterialCodeApplicationWorkflowAsync(Guid applicationId, MaterialCodeWorkflowState state, string actor, DateTimeOffset occurredAt, string detail, CancellationToken cancellationToken);
    Task<bool> HasMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken);
    Task<int> CountMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken);
    Task<string> ReserveNextMaterialCodeAsync(MaterialCategory category, long minimumCurrentSequence, CancellationToken cancellationToken);
    Task<long> GetMaterialCodeStartSequenceAsync(CancellationToken cancellationToken);
    Task<long> SaveMaterialCodeStartSequenceAsync(long startSequence, DateTimeOffset updatedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialApprovalRule>> GetMaterialApprovalRulesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialApprovalRule>> SaveMaterialApprovalRulesAsync(IReadOnlyList<MaterialApprovalRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialDuplicateRule>> GetMaterialDuplicateRulesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialDuplicateRule>> SaveMaterialDuplicateRulesAsync(IReadOnlyList<MaterialDuplicateRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken);
    Task<PdmMaterial> CreateMaterialAsync(PdmMaterial material, MaterialCategory category, CancellationToken cancellationToken);
    Task<IReadOnlyList<PdmMaterial>> CreateMaterialsAsync(IReadOnlyList<MaterialCreation> creations, CancellationToken cancellationToken);
    Task<PdmMaterial> UpsertU9MaterialAsync(PdmMaterial material, CancellationToken cancellationToken);
    Task<IReadOnlyList<U9SyncMarker>> ListU9SyncMarkersAsync(string category, string scope, Guid? cycle, CancellationToken ct);
    Task<U9BatchResult> ApplyU9BatchAsync(U9SyncBatch batch, CancellationToken ct);
    Task<IReadOnlyList<U9MaterialDifference>> ListU9DifferencesAsync(IReadOnlyList<string> categories, Guid runId, CancellationToken ct);
    Task MarkU9MaterialsObservedAsync(
        string categoryCode,
        IReadOnlyCollection<string> materialCodes,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken);
    Task<int> RecordMissingU9MaterialsAsync(
        string categoryCode,
        DateTimeOffset synchronizedSince,
        string actor,
        DateTimeOffset archivedAt,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? verifiedMissing = null);
    Task<PdmMaterial> UpdateMaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken);
    Task<PdmMaterial> UpdatePlmMetadataAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken);
    Task<PdmMaterial> ClassifyU9MaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken);
    Task<(PdmMaterial Material, MaterialSyncTask Task)> UpdateAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        MaterialSyncTask task,
        AuditEntry audit,
        CancellationToken cancellationToken);
    Task<PdmMaterial> ArchiveMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset archivedAt, CancellationToken cancellationToken);
    Task<PdmMaterial> ReactivateMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset reactivatedAt, CancellationToken cancellationToken, bool u9StateConfirmed = false);
    Task<IReadOnlyList<string>> ListUnobservedU9CodesAsync(string categoryCode, DateTimeOffset synchronizedSince, CancellationToken cancellationToken);
    Task<PdmMaterial> DeleteLocalMaterialAsync(Guid materialId, long expectedRowVersion, bool u9AbsenceConfirmed, CancellationToken cancellationToken);
    Task LinkBomItemsAsync(IReadOnlyList<Guid> bomItemIds, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken, IReadOnlyList<BomItem>? expectedRows = null);
    Task LinkBomItemAsync(Guid bomItemId, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken);
    Task UnlinkBomItemAsync(Guid bomItemId, CancellationToken cancellationToken, BomItem? expectedRow = null);
    Task<IReadOnlyList<MaterialCategory>> ListCategoriesAsync(bool includeHidden, CancellationToken cancellationToken);
    Task<MaterialCategory?> FindCategoryAsync(string categoryCode, CancellationToken cancellationToken);
    Task<MaterialCategory> SaveCategoryAsync(MaterialCategory category, long? expectedRowVersion, CancellationToken cancellationToken);
    Task<MaterialCategory> AdvanceCategoryCounterAsync(MaterialCategory category, long minimumValue, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialCategoryRule>> ListCategoryRulesAsync(CancellationToken cancellationToken);
    Task<MaterialCategoryRule?> FindCategoryRuleAsync(MaterialKind kind, CancellationToken cancellationToken);
    Task<MaterialCategoryRule> SaveCategoryRuleAsync(MaterialCategoryRule rule, CancellationToken cancellationToken);
    Task<(PdmMaterial Material, MaterialSyncTask Task)> ApproveAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        string u9CategoryCode,
        MaterialSyncTask task,
        AuditEntry audit,
        CancellationToken cancellationToken,
        string? confirmedBrand = null);
    Task<IReadOnlyList<MaterialSyncTask>> ListSyncTasksAsync(CancellationToken cancellationToken, bool includeCompletedBy = false);
    Task<MaterialSyncTask?> FindSyncTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task<MaterialSyncTask> RetrySyncTaskAsync(
        Guid taskId,
        string payloadJson,
        string payloadSha256,
        DateTimeOffset retriedAt,
        CancellationToken cancellationToken);
    Task<MaterialSyncTask> ScheduleSyncTaskAsync(Guid taskId, DateTimeOffset dueAt, CancellationToken cancellationToken);
    Task<MaterialSyncBatch> CreateSyncBatchAsync(MaterialSyncBatch batch, CancellationToken cancellationToken,
        Guid? bomHeaderApplicationId = null, bool automatic = false);
    Task<MaterialSyncBatch?> FindSyncBatchAsync(Guid batchId, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialSyncBatch>> ListRecentSyncBatchesAsync(string actor, int limit, CancellationToken cancellationToken);
    Task<IReadOnlyList<MaterialSyncBatchItem>> ListSyncBatchItemsForTaskAsync(Guid taskId, CancellationToken cancellationToken);
    Task<MaterialSyncBatchClaim?> ClaimNextSyncBatchItemAsync(DateTimeOffset now, DateTimeOffset leaseExpiresAt, CancellationToken cancellationToken);
    Task<MaterialSyncBatch> CompleteSyncBatchItemAsync(
        Guid batchId,
        Guid itemId,
        MaterialSyncBatchItemStatus status,
        string? message,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken);
    Task<(PdmMaterial Material, MaterialSyncTask Task)> ReassignMaterialCodeAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        string previousMaterialCode,
        MaterialSyncTask previousTask,
        MaterialSyncTask replacementTask,
        AuditEntry audit,
        CancellationToken cancellationToken);
    Task<MaterialSyncTask> BeginSyncTaskAsync(Guid taskId, DateTimeOffset startedAt, CancellationToken cancellationToken);
    Task<(PdmMaterial Material, MaterialSyncTask Task)> CompleteSyncTaskAsync(
        Guid taskId,
        string? u9ItemId,
        string u9ItemCode,
        string responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken);
    Task<MaterialSyncTask> FailSyncTaskAsync(
        Guid taskId,
        MaterialSyncStatus status,
        string error,
        string? responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken);
    Task<U9MaterialFullSyncRun?> GetLatestU9MaterialFullSyncRunAsync(CancellationToken cancellationToken);
    Task<U9MaterialFullSyncRun?> GetLatestCompletedU9MaterialFullSyncRunAsync(CancellationToken cancellationToken);
    Task<IReadOnlyDictionary<string, int>> CountMaterialsByCategoryAsync(CancellationToken cancellationToken);
    Task<U9MaterialFullSyncSettings> GetU9MaterialFullSyncSettingsAsync(CancellationToken cancellationToken);
    Task<U9MaterialFullSyncSettings> SaveU9MaterialFullSyncSettingsAsync(U9MaterialFullSyncSettings settings, CancellationToken cancellationToken);
    Task<U9MaterialFullSyncRun> SaveU9MaterialFullSyncRunAsync(U9MaterialFullSyncRun run, CancellationToken cancellationToken,
        IReadOnlyList<U9MissingCheck>? missing = null);
    Task<U9MaterialIntegrationConfiguration> GetIntegrationConfigurationAsync(CancellationToken cancellationToken);
    Task<U9MaterialIntegrationConfiguration> SaveIntegrationConfigurationAsync(U9MaterialIntegrationConfiguration configuration, CancellationToken cancellationToken);
}

public sealed record MaterialAttachmentUploadSession(
    Guid Id,
    Guid MaterialId,
    string MaterialCode,
    MaterialAttachmentKind Kind,
    string FileName,
    long TotalLength,
    int ChunkSize,
    string ExpectedSha256,
    long ReceivedLength,
    string StorageRoot,
    string Owner,
    DateTimeOffset ExpiresAt);

public sealed record StoredMaterialAttachment(
    Guid MaterialId,
    MaterialAttachmentKind Kind,
    string OriginalFileName,
    string StorageRoot,
    string RelativePath,
    long Length,
    string Sha256,
    DateTimeOffset StoredAt);

public sealed record MaterialAttachmentDownload(MaterialAttachment Attachment, Stream Content);

public interface IMaterialAttachmentStorage
{
    Task<MaterialAttachmentUploadSession> StartUploadAsync(
        Guid materialId,
        string materialCode,
        MaterialAttachmentKind kind,
        string fileName,
        long totalLength,
        string expectedSha256,
        string storageRoot,
        string owner,
        CancellationToken cancellationToken);
    Task<MaterialAttachmentUploadSession> WriteChunkAsync(Guid sessionId, int chunkIndex, Stream content, string actor, CancellationToken cancellationToken);
    Task<StoredMaterialAttachment> CompleteUploadAsync(Guid sessionId, string actor, CancellationToken cancellationToken);
    Task VerifyAsync(MaterialAttachment attachment, CancellationToken cancellationToken);
    Task<Stream> OpenReadAsync(MaterialAttachment attachment, CancellationToken cancellationToken);
    Task DiscardAsync(StoredMaterialAttachment file, CancellationToken cancellationToken);
}

public interface IU9SecretProtector
{
    string Protect(string secret);
    string Unprotect(string ciphertext);
}
