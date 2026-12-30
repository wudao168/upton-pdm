using Upton.Pdm.Domain;

namespace Upton.Pdm.Api;

public sealed record SetMaterialCoverRequest(Guid? AttachmentId, long ExpectedRowVersion);
public sealed record ReplaceMaterialImagesRequest(IReadOnlyList<Guid> AttachmentIds, Guid? CoverAttachmentId, long ExpectedRowVersion);

public sealed record SaveMaterialRequest(
    string? MaterialCode,
    string Name,
    string Kind,
    string SupplyMode,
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

public sealed record CreateMaterialFromBomRequest(Guid ProjectId, Guid BomItemId);

public sealed record StartMaterialAttachmentUploadRequest(
    string Kind,
    string FileName,
    long TotalLength,
    string Sha256);

public sealed record SaveMaterialCategoryRuleRequest(
    string PdmKind,
    string U9CategoryCode,
    string U9CategoryName,
    string DefaultSupplyMode,
    bool IsEnabled);

public sealed record SaveMaterialCategoryRequest(
    string Code,
    string Name,
    string? ParentCode,
    string? U9CategoryId,
    string? PdmKind,
    string DefaultSupplyMode,
    bool AllowCreate,
    bool IsVisible,
    bool IsActive,
    string? NumberPrefix,
    int SequenceLength,
    string? CounterScope,
    int SortOrder,
    long? ExpectedRowVersion = null);

public sealed record CalibrateMaterialCategoryCounterRequest(string LastMaterialCode);

public sealed record UpdateMaterialNumberingSettingsRequest(long StartSequence);

public sealed record MaterialApprovalRuleRequest(string CategoryCode, bool RequiresApproval);

public sealed record UpdateMaterialApprovalRulesRequest(IReadOnlyList<MaterialApprovalRuleRequest> Rules);

public sealed record MaterialDuplicateRuleRequest(string CategoryCode, IReadOnlyList<string> Fields);

public sealed record UpdateMaterialDuplicateRulesRequest(IReadOnlyList<MaterialDuplicateRuleRequest> Rules);

public sealed record U9MaterialSampleRequest(
    IReadOnlyList<string>? CategoryCodes,
    int LimitPerCategory = 10);

public sealed record U9MaterialCodeSyncRequest(IReadOnlyList<string>? MaterialCodes);
public sealed record ClassifyU9MaterialRequest(string Kind, long ExpectedRowVersion);

public sealed record CreateMaterialSyncBatchRequest(IReadOnlyList<Guid> TaskIds);

public sealed record LinkBomMaterialsRequest(Guid ProjectId, IReadOnlyList<Guid> BomItemIds, Guid MaterialId, bool RequireMatchingCode = false);
public sealed record LinkBomMaterialRequest(Guid ProjectId, Guid BomItemId, Guid MaterialId, bool RequireMatchingCode = false);

public sealed record ResolveMaterialCodesRequest(Guid ProjectId, IReadOnlyList<Guid> BomItemIds, bool ApplyMatches = false);
public sealed record ValidateBomMaterialCodesRequest(Guid ProjectId, IReadOnlyList<Upton.Pdm.Application.BomItemInput> Items, BomKind? Kind = null);

public sealed record ApplyMaterialCodesRequest(Guid ProjectId, IReadOnlyList<Guid> BomItemIds);

public sealed record DecideMaterialCodeApplicationRequest(long ExpectedRowVersion, bool Approved, string? Comment, string? CategoryCode = null, bool EmergencySubstitute = false, string? EmergencyReason = null, string? BusinessNote = null);
public sealed record WithdrawMaterialCodeApplicationRequest(long ExpectedRowVersion);

public sealed record RejectMaterialRequest(long ExpectedRowVersion, string? Comment);

public sealed record UpdateU9MaterialIntegrationRequest(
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
