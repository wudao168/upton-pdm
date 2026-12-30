using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class MaterialService(
    IMaterialRepository materials,
    IPdmRepository repository,
    IU9SecretProtector secretProtector,
    IU9OpenApiClient u9Client,
    TimeProvider timeProvider,
    WorkflowNotificationService? workflowNotifications = null, MaterialBrandService? brandCatalog = null,
    HistoricalBomProtectionService? historyProtection = null)
{
    private const string PendingApplicationCodePrefix = "PDM-PENDING-";
    private const long DefaultMaterialCodeStartSequence = 1_000_000;
    private const long MaximumMaterialCodeStartSequence = 9_999_999;
    private const int U9MaterialReferencePageSize = 1000;
    private const int MaximumU9MaterialReferencePages = 100;
    private const int ExpiredU9TokenResponseCode = 402;
    private static readonly HashSet<string> DuplicateRuleFields = new(StringComparer.OrdinalIgnoreCase) { "Name", "Specification", "Brand" };

    public const string DuplicateProcessMessage =
        "该零件已有相同材质、表面处理和热处理的物料，请直接调整已有物料的数量。如需复制，请至少修改其中一项。";

    private static string NormalizeProcessValue(string? text) => text?.Trim() switch
    {
        null or "" or "无" or "-" or "—" or "－" or "未处理" or "不处理" => "",
        var value => value
    };

    internal static bool SameProcessValue(string? left, string? right) =>
        string.Equals(NormalizeProcessValue(left), NormalizeProcessValue(right), StringComparison.OrdinalIgnoreCase);

    public static bool SameManufacturingProcess(BomItem left, BomItem right) =>
        SameProcessValue(left.Material, right.Material) && SameProcessValue(left.SurfaceTreatment, right.SurfaceTreatment)
        && SameProcessValue(left.HeatTreatment, right.HeatTreatment);

    // The persisted BOM identity includes the process variant. Name, model and brand may all match the original.
    private static bool IsMaterialCopy(BomItem item)
    {
        if (!item.CopiedFromBomItemId.HasValue && !item.CopiedFromReleasePackageId.HasValue && item.Source != "MaterialCopy") return false;
        if (item.Kind != BomKind.NonStandard || item.Source != "MaterialCopy" || item.SourceDocumentId is null
            || !item.CopiedFromBomItemId.HasValue || !item.CopiedFromReleasePackageId.HasValue || item.CopiedFromBomItemId == item.Id
            || item.SourceInstancePath != $"material-copy/{item.Id:N}")
            throw new PdmConflictException("非标件副本来源不完整，请核对原发布包和BOM。");
        return true;
    }

    private static Guid CopyMaterialId(Guid bomItemId) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"bom-material-copy:{bomItemId:N}")).AsSpan(0, 16));

    public static void RequireCopyMaterial(BomItem item, PdmMaterial? material)
    {
        if (material is null ? !string.IsNullOrWhiteSpace(item.DrawingNumber)
            : material.Id != CopyMaterialId(item.Id) || material.SourceBomItemId != item.Id
              || material.Kind != MaterialKind.NonStandard || material.MasterOwner != MaterialMasterOwner.Pdm
              || !string.IsNullOrWhiteSpace(item.DrawingNumber) && !string.Equals(item.DrawingNumber, material.MaterialCode, StringComparison.OrdinalIgnoreCase))
            throw new PdmConflictException("非标件副本只能使用终审后为该行独立生成的料号，请核对料品关联。");
    }

    private static void RequireManualMaterialLinkAllowed(BomItem item)
    {
        if (IsMaterialCopy(item)) throw new PdmRuleException("非标件副本在终审后独立分配料号，不能手动关联或解除料品。");
    }

    public async Task<IReadOnlyList<string>> ListMaterialBrandsAsync(string? query, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        return await materials.ListMaterialBrandsAsync(query, cancellationToken);
    }

    public Task<IReadOnlyList<PdmMaterial>> ListMaterialsAsync(string? query, string? categoryCode, bool includeArchived, int limit, CancellationToken cancellationToken) =>
        materials.ListMaterialsAsync(query, categoryCode, includeArchived, limit, cancellationToken);

    public async Task<IReadOnlyList<PdmMaterial>> ListMaterialsAsync(string? query, string? categoryCode, bool includeArchived, int limit, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        return await materials.ListMaterialsAsync(query, categoryCode, includeArchived, limit, cancellationToken);
    }

    public async Task<IReadOnlyList<PdmMaterial>> MatchApprovedMaterialsAsync(string field, string value, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        if (field is not ("drawingNumber" or "specification" or "name")) throw new PdmRuleException("仅支持按物料编码、型号或名称精确匹配。");
        if (string.IsNullOrWhiteSpace(value)) return [];
        if (field == "name" || field == "specification")
        {
            var matches = field == "name" ? await materials.FindApprovedMaterialsByNameAsync(value.Trim(), cancellationToken)
                : await materials.FindApprovedMaterialsBySpecificationAsync(value.Trim(), cancellationToken);
            return matches.Where(material => material.Kind != MaterialKind.Unclassified).ToArray();
        }
        var material = await materials.FindMaterialByCodeAsync(value.Trim(), cancellationToken);
        return material is { IsArchived: false, ApprovalStatus: MaterialApprovalStatus.Approved, Kind: not MaterialKind.Unclassified } ? [material] : [];
    }

    public async Task<MaterialPage> ListMaterialPageAsync(
        string? query,
        string? categoryCode,
        string? brand,
        bool includeArchived,
        int page,
        int pageSize,
        string actor,
        UserRole role,
        CancellationToken cancellationToken,
        string? createdAtOrder = null, bool ordinaryOnly = false, string? sortBy = null, string? sortOrder = null,
        MaterialPickerFilter? picker = null)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        if (createdAtOrder is not (null or "" or "asc" or "desc")) throw new PdmRuleException("创建时间排序仅支持asc或desc。");
        if (sortBy is not (null or "" or "materialCode" or "name" or "specification" or "brand" or "createdBy" or "createdAt")) throw new PdmRuleException("料品排序字段不受支持。");
        if (sortOrder is not (null or "" or "asc" or "desc")) throw new PdmRuleException("料品排序方向仅支持asc或desc。");
        return await materials.ListMaterialPageAsync(query, categoryCode, brand, includeArchived, page, pageSize, cancellationToken, createdAtOrder, ordinaryOnly, sortBy, sortOrder, picker);
    }

    public async Task<IReadOnlyList<PdmMaterial>> ListPendingMasterMaterialsAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialView, cancellationToken);
        var headers = (await materials.ListBomHeaderMaterialLinksAsync(cancellationToken)).Select(link => link.MaterialId).ToHashSet();
        return (await materials.ListPendingMasterMaterialsAsync(cancellationToken)).Where(item => !headers.Contains(item.Id)).ToArray();
    }

    public Task<IReadOnlyList<MaterialCategory>> ListCategoriesAsync(bool includeHidden, CancellationToken cancellationToken) =>
        materials.ListCategoriesAsync(includeHidden, cancellationToken);

    public async Task<MaterialNumberingSettings> GetNumberingSettingsAsync(
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        return new(await materials.GetMaterialCodeStartSequenceAsync(cancellationToken));
    }

    public async Task<MaterialNumberingSettings> UpdateNumberingSettingsAsync(
        long startSequence,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        if (startSequence is < DefaultMaterialCodeStartSequence or > MaximumMaterialCodeStartSequence)
            throw new PdmRuleException("PLM起始流水号必须是1000000到9999999之间的7位数字。");
        var saved = await materials.SaveMaterialCodeStartSequenceAsync(startSequence, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material.numbering.baseline.update", "global",
            $"设置PLM全局7位起始流水号：{saved}；现有更高流水不会回退。", cancellationToken);
        return new(saved);
    }

    public async Task<IReadOnlyList<MaterialApprovalRule>> GetApprovalRulesAsync(
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var saved = (await materials.GetMaterialApprovalRulesAsync(cancellationToken))
            .ToDictionary(rule => rule.CategoryCode, StringComparer.OrdinalIgnoreCase);
        return (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(category => category.AllowCreate && category.IsActive && category.IsVisible && category.PdmKind is not null)
            .OrderBy(category => category.SortOrder)
            .ThenBy(category => category.Code, StringComparer.OrdinalIgnoreCase)
            .Select(category => saved.TryGetValue(category.Code, out var rule)
                ? rule with { CategoryCode = category.Code }
                : DefaultApprovalRule(category.Code))
            .ToArray();
    }

    public async Task<IReadOnlyList<MaterialApprovalRule>> UpdateApprovalRulesAsync(
        IReadOnlyList<MaterialApprovalRule> rules,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var creatableCategories = (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(category => category.AllowCreate && category.IsActive && category.IsVisible && category.PdmKind is not null)
            .ToDictionary(category => category.Code, StringComparer.OrdinalIgnoreCase);
        var normalized = rules
            .Select(rule => rule with { CategoryCode = Required(rule.CategoryCode, "料品分类编码") })
            .ToArray();
        if (normalized.Select(rule => rule.CategoryCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new PdmRuleException("同一料品分类只能配置一条审核规则。");
        if (normalized.Any(rule => !creatableCategories.ContainsKey(rule.CategoryCode)))
            throw new PdmRuleException("审核规则只能配置在允许创建、启用且可见的料品分类上。");
        var saved = await materials.SaveMaterialApprovalRulesAsync(normalized, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material.approval-rules.update", "global",
            $"更新新增料品审核规则：{string.Join("；", saved.Select(rule => $"{rule.CategoryCode}={(rule.RequiresApproval ? "需审核" : "免审核")}"))}", cancellationToken);
        return saved;
    }

    public async Task<IReadOnlyList<MaterialDuplicateRule>> GetDuplicateRulesAsync(
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var saved = (await materials.GetMaterialDuplicateRulesAsync(cancellationToken))
            .ToDictionary(rule => rule.CategoryCode, StringComparer.OrdinalIgnoreCase);
        return (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(category => category.AllowCreate && category.IsActive && category.IsVisible && category.PdmKind is not null)
            .OrderBy(category => category.SortOrder)
            .ThenBy(category => category.Code, StringComparer.OrdinalIgnoreCase)
            .Select(category => saved.TryGetValue(category.Code, out var rule)
                ? NormalizeDuplicateRule(rule)
                : DefaultDuplicateRule(category))
            .ToArray();
    }

    public async Task<IReadOnlyList<MaterialDuplicateRule>> UpdateDuplicateRulesAsync(
        IReadOnlyList<MaterialDuplicateRule> rules,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var creatableCategories = (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(category => category.AllowCreate && category.IsActive && category.IsVisible && category.PdmKind is not null)
            .ToDictionary(category => category.Code, StringComparer.OrdinalIgnoreCase);
        var normalized = rules.Select(NormalizeDuplicateRule).ToArray();
        if (normalized.Select(rule => rule.CategoryCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new PdmRuleException("同一料品分类只能配置一条查重规则。");
        if (normalized.Any(rule => !creatableCategories.ContainsKey(rule.CategoryCode)))
            throw new PdmRuleException("查重规则只能配置在允许创建、启用且可见的料品分类上。");
        var saved = await materials.SaveMaterialDuplicateRulesAsync(normalized, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material.duplicate-rules.update", "global",
            $"更新料品查重规则：{string.Join("；", saved.Select(rule => $"{rule.CategoryCode}={string.Join('+', rule.Fields)}"))}", cancellationToken);
        return saved;
    }

    public async Task<IReadOnlyList<MaterialCategory>> ListCategoriesAsync(bool includeHidden, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        return await materials.ListCategoriesAsync(includeHidden, cancellationToken);
    }

    public Task<IReadOnlyList<MaterialCategoryRule>> ListCategoryRulesAsync(CancellationToken cancellationToken) =>
        materials.ListCategoryRulesAsync(cancellationToken);

    public async Task<IReadOnlyList<MaterialCategoryRule>> ListCategoryRulesAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialView, PermissionCodes.BomEdit, PermissionCodes.StandardLibraryView], cancellationToken);
        return await materials.ListCategoryRulesAsync(cancellationToken);
    }

    public Task<IReadOnlyList<MaterialSyncTask>> ListSyncTasksAsync(CancellationToken cancellationToken) =>
        materials.ListSyncTasksAsync(cancellationToken);

    public async Task<IReadOnlyList<MaterialSyncTask>> ListSyncTasksAsync(string actor, UserRole role, CancellationToken cancellationToken, bool ordinaryOnly = false)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialView, cancellationToken);
        var tasks = await materials.ListSyncTasksAsync(cancellationToken, includeCompletedBy: true);
        if (!ordinaryOnly) return tasks;
        var headers = (await materials.ListBomHeaderMaterialLinksAsync(cancellationToken)).Select(link => link.MaterialId).ToHashSet();
        return tasks.Where(task => !headers.Contains(task.MaterialId)).ToArray();
    }

    public async Task<IReadOnlyList<MaterialCodeApplication>> ListCodeApplicationsAsync(Guid? projectId, MaterialCodeApplicationStatus? status, string actor, UserRole role, CancellationToken cancellationToken, bool businessInbox = false)
    {
        if (projectId.HasValue && !await repository.HasProjectContentReadAccessAsync(projectId.Value, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前账号无权查看该项目的料品引用。");
        var result = new List<MaterialCodeApplication>();
        var applications = await materials.ListMaterialCodeApplicationsAsync(projectId, status, cancellationToken);
        if (applications.Count == 0) return result;
        var ids = applications.Where(application => application.BomHeaderKind is not null).Select(x => x.ProjectId).Distinct().ToArray();
        var missing = ids.Where(id => !AuthorizationPolicy.TryGetRequestProjectGrant(id, actor, out _)).ToArray();
        var grants = await AuthorizationPolicy.ReadProjectGrantsAsync(repository, missing,
            missing.Length == 0 ? [] : await repository.FindProjectsAsync(missing, cancellationToken), actor, cancellationToken);
        var checks = new ApprovalListChecks();
        var user = await repository.FindUserAsync(actor, cancellationToken);
        var materialView = await repository.HasUserPermissionAsync(actor, role, PermissionCodes.MaterialView, cancellationToken);
        foreach (var application in applications)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (application.BomHeaderKind is null)
            {
                if (!await IsEligibleForMaterialApprovalAsync(application, user, cancellationToken)) continue;
                var item = await WithApprovalCapabilitiesAsync(application, actor, role, cancellationToken, businessInbox, checks, user);
                if (materialView || item.CanDecide == true || item.CanEmergencyDecide || SameCode(actor, item.RequestedBy)) result.Add(item);
                continue;
            }
            var grant = AuthorizationPolicy.TryGetRequestProjectGrant(application.ProjectId, actor, out var current)
                ? current : grants.GetValueOrDefault(application.ProjectId);
            if (grant?.Allows(PermissionCodes.ProjectContentView) != true) continue;
            result.Add(application with { CanDecide = false, CanEmergencyDecide = false });
        }
        return result;
    }

    public Task<IReadOnlyList<MaterialCodeApplication>> ListCodeApplicationsAsync(
        Guid? projectId,
        MaterialCodeApplicationStatus? status,
        CancellationToken cancellationToken) =>
        materials.ListMaterialCodeApplicationsAsync(projectId, status, cancellationToken);

    public async Task<IReadOnlyList<MaterialCodeResolution>> ValidateStandardBomMaterialCodesAsync(
        Guid projectId, IReadOnlyList<BomItemInput> inputs, string actor, UserRole role, CancellationToken cancellationToken, BomKind? kind = null)
    {
        if (!await repository.HasProjectContentReadAccessAsync(projectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        if (kind is not (null or BomKind.Standard or BomKind.Electrical))
            throw new PdmRuleException("只有标准件和电气件BOM支持料号核对。");
        var byCode = (await materials.FindMaterialsByCodesAsync(inputs.Select(item => item.DrawingNumber.Trim())
            .Where(code => code.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken))
            .ToDictionary(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase);
        var results = new List<MaterialCodeResolution>(inputs.Count);
        MaterialDuplicateRule? duplicateRule = null;
        if (kind is { } draftKind && inputs.Any(item => !byCode.ContainsKey(item.DrawingNumber.Trim()))
            && await ProjectPermissionPolicy.CanAsync(repository, projectId, actor, role, PermissionCodes.BomEdit, cancellationToken)
            && await ProjectPermissionPolicy.CanAsync(repository, projectId, actor, role, BomMaterialRowUpdatePermission(draftKind), cancellationToken))
            duplicateRule = await GetBomMaterialDuplicateRuleAsync(draftKind, cancellationToken);
        var duplicateCache = new Dictionary<string, IReadOnlyList<PdmMaterial>>(StringComparer.OrdinalIgnoreCase);
        foreach (var input in inputs)
        {
            var item = new BomItem(input.Id ?? Guid.NewGuid(), projectId, kind ?? BomKind.Standard, input.Sequence,
                input.DrawingNumber, input.Name, input.Quantity, input.Unit, input.Material, input.Specification,
                input.Revision, input.IsComplete) { Brand = input.Brand };
            if (byCode.TryGetValue(input.DrawingNumber.Trim(), out var material) || duplicateRule is null)
                results.Add(CheckCodedBomMaterial(item, material));
            else
                results.Add(CheckUnlinkedBomMaterial(item, duplicateRule,
                    await FindBomMaterialDuplicatesAsync(item, duplicateRule, duplicateCache, cancellationToken)));
        }
        return results;
    }

    public async Task<IReadOnlyList<MaterialCodeResolution>> ResolveStandardBomMaterialsAsync(ResolveMaterialCodesCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        if (!await repository.HasProjectContentReadAccessAsync(command.ProjectId, actor, role, cancellationToken))
            throw new UnauthorizedAccessException("当前用户没有该项目的读取权限。");
        var items = new List<BomItem>();
        foreach (var itemId in command.BomItemIds.Distinct())
        {
            var item = await repository.FindBomItemAsync(command.ProjectId, itemId, cancellationToken)
                ?? throw new PdmNotFoundException("BOM物料不存在。");
            if (item.Kind is not (BomKind.Standard or BomKind.Electrical)) throw new PdmRuleException("只有标准件和电气件BOM支持料号核对与申请。");
            items.Add(item);
        }
        var materialsByCode = (await materials.FindMaterialsByCodesAsync(
                items.Where(item => !string.IsNullOrWhiteSpace(item.DrawingNumber)).Select(item => item.DrawingNumber).ToArray(), cancellationToken))
            .ToDictionary(material => material.MaterialCode, StringComparer.OrdinalIgnoreCase);
        if (items.Count == 0) return [];
        var bomKind = items[0].Kind;
        if (items.Any(item => item.Kind != bomKind)) throw new PdmRuleException("请分别核对标准件与电气件料号。");
        var duplicateRule = await GetBomMaterialDuplicateRuleAsync(bomKind, cancellationToken);
        var duplicateCache = new Dictionary<string, IReadOnlyList<PdmMaterial>>(StringComparer.OrdinalIgnoreCase);
        var pendingBySignature = new Dictionary<string, MaterialCodeApplication>(StringComparer.OrdinalIgnoreCase);
        foreach (var application in await materials.ListMaterialCodeApplicationsAsync(null, MaterialCodeApplicationStatus.Pending, cancellationToken))
        {
            var signature = MaterialRequestSignature(application.BomItemName, application.Specification, application.Brand, duplicateRule.Fields);
            if (signature is not null) pendingBySignature.TryAdd(signature, application);
        }
        var pendingByBomItem = (await materials.ListMaterialCodeApplicationsAsync(command.ProjectId, MaterialCodeApplicationStatus.Pending, cancellationToken))
            .Where(application => application.BomItemId is not null)
            .GroupBy(application => application.BomItemId!.Value)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(application => application.RequestedAt).First());
        var approvedByBomItem = (await materials.ListMaterialCodeApplicationsAsync(command.ProjectId, MaterialCodeApplicationStatus.Approved, cancellationToken))
            .Where(application => application.BomItemId is not null)
            .GroupBy(application => application.BomItemId!.Value)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(application => application.RequestedAt).First());
        var results = new List<MaterialCodeResolution>();
        foreach (var item in items)
        {
            if (pendingByBomItem.TryGetValue(item.Id, out var pending))
            {
                results.Add(new(item.Id, MaterialCodeResolutionStatus.ApplicationPending, null, [], pending));
                continue;
            }
            if (approvedByBomItem.TryGetValue(item.Id, out var approvedApplication)
                && approvedApplication.WorkflowState != MaterialCodeWorkflowState.Completed
                && (string.IsNullOrWhiteSpace(item.DrawingNumber) || SameCode(item.DrawingNumber, approvedApplication.MaterialCode)))
            {
                var approvedMaterial = materialsByCode.GetValueOrDefault(item.DrawingNumber.Trim());
                if (approvedApplication.MaterialId is Guid materialId && approvedMaterial?.Id != materialId)
                    approvedMaterial = await materials.FindMaterialAsync(materialId, cancellationToken);
                results.Add(new(item.Id, MaterialCodeResolutionStatus.ApplicationApproved, approvedMaterial, approvedMaterial is null ? [] : [approvedMaterial], approvedApplication));
                continue;
            }
            if (materialsByCode.TryGetValue(item.DrawingNumber.Trim(), out var codedMaterial))
            {
                results.Add(CheckCodedBomMaterial(item, codedMaterial));
                continue;
            }
            if (approvedApplication is not null && string.IsNullOrWhiteSpace(item.DrawingNumber))
            {
                var approvedMaterial = approvedApplication.MaterialId is Guid materialId ? await materials.FindMaterialAsync(materialId, cancellationToken) : null;
                results.Add(new(item.Id, MaterialCodeResolutionStatus.ApplicationApproved, approvedMaterial, approvedMaterial is null ? [] : [approvedMaterial], approvedApplication));
                continue;
            }
            var duplicates = await FindBomMaterialDuplicatesAsync(item, duplicateRule, duplicateCache, cancellationToken);
            var signature = MaterialRequestSignature(item, duplicateRule.Fields);
            var matchingPending = signature is not null ? pendingBySignature.GetValueOrDefault(signature) : null;
            results.Add(CheckUnlinkedBomMaterial(item, duplicateRule, duplicates, matchingPending));
        }
        return results;
    }

    public async Task<IReadOnlyList<MaterialCodeResolution>> ApplyForMaterialCodesAsync(ApplyMaterialCodesCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, command.ProjectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(command.ProjectId, cancellationToken);
        var resolutions = await ResolveStandardBomMaterialsAsync(new(command.ProjectId, command.BomItemIds), actor, role, cancellationToken);
        var applicationItems = new Dictionary<Guid, BomItem>();
        foreach (var resolution in resolutions)
        {
            var item = await repository.FindBomItemAsync(command.ProjectId, resolution.BomItemId, cancellationToken)
                ?? throw new PdmNotFoundException("BOM物料不存在。");
            await RequireBomKindEditAsync(command.ProjectId, item.Kind, actor, role, cancellationToken);
            if (BomMaterialCodeApplicationRules.IsRemoved(item))
                throw new PdmRuleException("BOM物料已删除，请恢复后重新申请料号。");
            EnsureMaterialCodeRequiredFields(item);
            applicationItems[item.Id] = item;
        }
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(command.ProjectId, cancellationToken), applicationItems.Values);
        var results = new List<MaterialCodeResolution>(resolutions.Count);
        var createdBySignature = new Dictionary<string, MaterialCodeApplication>(StringComparer.OrdinalIgnoreCase);
        if (applicationItems.Count == 0) return [];
        var duplicateRule = await GetBomMaterialDuplicateRuleAsync(applicationItems.Values.First().Kind, cancellationToken);
        var project = await repository.FindProjectAsync(command.ProjectId, cancellationToken)
            ?? throw new PdmNotFoundException("来源项目不存在，请刷新项目后重新申请料号。");
        var approvalTemplate = (await repository.GetSystemSettingsAsync(cancellationToken)).ApprovalWorkflows.MaterialCodeApplication;
        foreach (var resolution in resolutions)
        {
            // 没有料号（未匹配到料品主档）、图档带来的料号不在料品主档里，或主档记录已归档/未批准，
            // 都需要申请正式料号；型号、品牌不一致属于选错料号，应改用“引用物料”或修改BOM属性。
            var needsMaterialCode = resolution.Status is MaterialCodeResolutionStatus.NoMatch or MaterialCodeResolutionStatus.CodeNotFound
                || resolution.Status == MaterialCodeResolutionStatus.ValidationFailed
                   && resolution.Issues.All(issue => issue is "料品主档已归档" or "料品主档尚未批准");
            if (!needsMaterialCode)
            {
                results.Add(resolution);
                continue;
            }
            var item = applicationItems[resolution.BomItemId];
            var duplicates = await FindDuplicateMaterialsAsync(item.Name, item.Specification, item.Brand, duplicateRule, null, cancellationToken);
            if (duplicates.Count > 0)
            {
                results.Add(resolution with { Status = MaterialCodeResolutionStatus.ApplicationBlocked, Issues = [DuplicateConflictMessage(duplicateRule, duplicates)],
                    HasArchivedDuplicate = duplicates.Any(candidate => candidate.IsArchived) });
                continue;
            }
            var signature = MaterialRequestSignature(item, duplicateRule.Fields);
            if (signature is not null && createdBySignature.TryGetValue(signature, out var existingApplication))
            {
                results.Add(resolution with { Status = MaterialCodeResolutionStatus.ApplicationPending, Application = existingApplication });
                continue;
            }
            var now = timeProvider.GetUtcNow();
            var application = new MaterialCodeApplication(Guid.NewGuid(), command.ProjectId, resolution.BomItemId,
                MaterialCodeApplicationStatus.Pending, actor, now, null, null, null, null, null, 1)
            {
                CompanyId = project.OrganizationId,
                ProjectCode = project.Code,
                ProjectName = project.Name,
                RequestSnapshot = MaterialCodeRequestSnapshot.Capture(item),
                BomItemName = item.Name,
                Specification = item.Specification,
                Brand = item.Brand,
                Remark = item.Remark
            };
            if (approvalTemplate is not null)
                application = application with { ApprovalWorkflow = await new MaterialCodeApprovalWorkflow(repository, timeProvider).CreateAsync(application.CompanyId, actor, approvalTemplate, cancellationToken,
                    new Dictionary<string, object?> { ["MaterialName"] = item.Name, ["Specification"] = item.Specification, ["Brand"] = item.Brand, ["Remark"] = item.Remark }) };
            application = await materials.CreateMaterialCodeApplicationAsync(application, cancellationToken);
            if (workflowNotifications is not null) await workflowNotifications.CaptureMaterialAsync(application, cancellationToken);
            if (signature is not null) createdBySignature[signature] = application;
            await AuditAsync(actor, "material-code.application.create", application.Id, $"申请BOM物料料号：BOM {application.BomItemId}", cancellationToken);
            results.Add(resolution with { Status = MaterialCodeResolutionStatus.ApplicationPending, Application = application });
        }
        return results;
    }

    private static MaterialCodeResolution CheckCodedBomMaterial(BomItem item, PdmMaterial? material)
    {
        var issues = StandardBomMaterialMasterIssues(item, material);
        return new(item.Id, material is null ? MaterialCodeResolutionStatus.CodeNotFound
            : issues.Count == 0 ? MaterialCodeResolutionStatus.Verified : MaterialCodeResolutionStatus.ValidationFailed,
            material, material is null ? [] : [material], null) { Issues = issues };
    }

    private static MaterialCodeResolution CheckUnlinkedBomMaterial(BomItem item, MaterialDuplicateRule rule,
        IReadOnlyList<PdmMaterial> duplicates, MaterialCodeApplication? matchingPending = null)
    {
        var hasEnteredCode = !string.IsNullOrWhiteSpace(item.DrawingNumber);
        var candidates = duplicates.Where(candidate => candidate.ApprovalStatus == MaterialApprovalStatus.Approved && !candidate.IsArchived).ToArray();
        if (!hasEnteredCode && candidates.Length == 1)
        {
            var candidate = candidates[0];
            var issues = StandardBomMaterialMasterIssues(item, candidate);
            return new(item.Id, issues.All(issue => issue is "图档型号缺失" or "图档品牌缺失")
                ? MaterialCodeResolutionStatus.Matched : MaterialCodeResolutionStatus.ValidationFailed, candidate, candidates, null) { Issues = issues };
        }
        if (!hasEnteredCode && candidates.Length > 1)
            return new(item.Id, MaterialCodeResolutionStatus.Ambiguous, null, candidates, null) { Issues = [DuplicateConflictMessage(rule, candidates)] };
        if (!hasEnteredCode && matchingPending is not null)
            return new(item.Id, MaterialCodeResolutionStatus.ApplicationPending, null, [], matchingPending);
        if (duplicates.Count > 0)
            return new(item.Id, MaterialCodeResolutionStatus.ApplicationBlocked, null, [], null)
                { Issues = [DuplicateConflictMessage(rule, duplicates)], HasArchivedDuplicate = duplicates.Any(candidate => candidate.IsArchived) };
        return hasEnteredCode ? CheckCodedBomMaterial(item, null) : new(item.Id, MaterialCodeResolutionStatus.NoMatch, null, [], null);
    }

    private async Task<MaterialDuplicateRule> GetBomMaterialDuplicateRuleAsync(BomKind kind, CancellationToken cancellationToken)
    {
        var materialKind = kind == BomKind.Electrical ? MaterialKind.Electrical : MaterialKind.Standard;
        var rule = await RequireEnabledCategoryRuleAsync(materialKind, cancellationToken);
        var category = await RequireCreatableCategoryAsync(rule.U9CategoryCode, materialKind, cancellationToken);
        return await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
    }

    private async Task<IReadOnlyList<PdmMaterial>> FindBomMaterialDuplicatesAsync(BomItem item, MaterialDuplicateRule rule,
        Dictionary<string, IReadOnlyList<PdmMaterial>> cache, CancellationToken cancellationToken)
    {
        var signature = MaterialRequestSignature(item, rule.Fields);
        if (signature is null) return [];
        if (!cache.TryGetValue(signature, out var duplicates))
        {
            duplicates = await FindDuplicateMaterialsAsync(item.Name, item.Specification, item.Brand, rule, null, cancellationToken);
            cache.Add(signature, duplicates);
        }
        return duplicates;
    }

    internal static IReadOnlyList<string> StandardBomMaterialMasterIssues(BomItem item, PdmMaterial? material)
    {
        if (material is null) return ["料号不存在于料品主档"];
        item = WithCurrentMaterialMaster(item, material);
        var issues = new List<string>();
        if (material.IsArchived) issues.Add("料品主档已归档");
        if (material.ApprovalStatus != MaterialApprovalStatus.Approved) issues.Add("料品主档尚未批准");
        if (item.SourceDocumentId.HasValue && item.Kind == BomKind.Standard)
        {
            if (material.Kind != MaterialKind.Standard) issues.Add("料号不属于标准件");
            if (material.U9IsEffective == false) issues.Add("料品主档已停用");
        }
        Compare("型号", item.Specification, material.Specification);
        Compare("品牌", item.Brand, material.Brand, material.DisplayBrand);
        return issues;

        void Compare(string label, string? drawingValue, string? masterValue, string? canonicalValue = null)
        {
            if (string.IsNullOrWhiteSpace(drawingValue)) issues.Add($"图档{label}缺失");
            else if (string.IsNullOrWhiteSpace(masterValue)) issues.Add($"料品主档{label}缺失");
            else if (!string.Equals(drawingValue.Trim(), masterValue.Trim(), StringComparison.OrdinalIgnoreCase)
                && !string.Equals(drawingValue.Trim(), canonicalValue?.Trim(), StringComparison.OrdinalIgnoreCase))
                issues.Add($"{label}与料品主档不一致");
        }
    }

    internal static bool UsesCurrentMaterialMaster(BomItem item) =>
        !item.SourceDocumentId.HasValue && !item.IsManualUnmatched
        && item.Kind is BomKind.Standard or BomKind.Electrical
        && (item.Source is "EngineeringKit" or "MaterialRelation" || item.EngineeringKitReferenceId.HasValue);

    internal static BomItem WithCurrentMaterialMaster(BomItem item, PdmMaterial? material)
    {
        if (!UsesCurrentMaterialMaster(item) || material is null || material.IsArchived
            || material.ApprovalStatus != MaterialApprovalStatus.Approved
            || material.Kind != (item.Kind == BomKind.Standard ? MaterialKind.Standard : MaterialKind.Electrical)
            || !string.Equals(item.DrawingNumber.Trim(), material.MaterialCode, StringComparison.OrdinalIgnoreCase)) return item;
        return item with
        {
            Name = material.Name, Specification = material.Specification, Brand = material.Brand,
            Material = material.Material, SurfaceTreatment = material.SurfaceTreatment,
            Weight = material.Weight?.ToString(CultureInfo.InvariantCulture)
        };
    }

    internal static IReadOnlyList<string> StandardBomMaterialMasterBlockingIssues(BomItem item, PdmMaterial? material) =>
        StandardBomMaterialMasterIssues(item, material)
            .Where(issue => issue is not ("图档型号缺失" or "图档品牌缺失"))
            .ToArray();

    internal static IReadOnlyList<string> StandardBomMaterialMasterDifferenceFields(BomItem item, PdmMaterial? material)
    {
        if (string.IsNullOrWhiteSpace(item.DrawingNumber)) return [];
        if (material is null) return ["物料编码"];

        var fields = new List<string>();
        if (material.IsArchived || material.ApprovalStatus != MaterialApprovalStatus.Approved
            || material.Kind != MaterialKind.Standard || material.U9IsEffective == false)
            fields.Add("物料编码");
        if (!SameRequiredValue(item.Specification, material.Specification))
            fields.Add("型号");
        if (!SameRequiredValue(item.Brand, material.Brand))
            fields.Add("品牌");
        return fields;

        static bool SameRequiredValue(string? left, string? right) =>
            !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string? MaterialRequestSignature(BomItem item, IReadOnlyList<string> fields)
        => MaterialRequestSignature(item.Name, item.Specification, item.Brand, fields);

    private static string? MaterialRequestSignature(string? name, string? specification, string? brand, IReadOnlyList<string> fields)
    {
        var values = fields.Select(field => DuplicateFieldValue(field, name, specification, brand)?.Trim().ToUpperInvariant()).ToArray();
        return values.Length == 0 || values.Any(string.IsNullOrWhiteSpace) ? null : string.Concat(values.Select(value => $"{value!.Length}:{value}"));
    }

    private static MaterialDuplicateRule DefaultDuplicateRule(MaterialCategory category) => new(
        category.Code,
        category.PdmKind switch
        {
            MaterialKind.Standard or MaterialKind.Electrical => ["Specification", "Brand"],
            MaterialKind.Product => ["Name"],
            _ => ["Name", "Specification"]
        });

    private static MaterialDuplicateRule NormalizeDuplicateRule(MaterialDuplicateRule rule)
    {
        var categoryCode = rule.CategoryCode?.Trim() ?? string.Empty;
        if (categoryCode.Length == 0) throw new PdmRuleException("查重规则必须指定料品分类。");
        var fields = rule.Fields
            .Where(field => !string.IsNullOrWhiteSpace(field))
            .Select(field => CanonicalDuplicateRuleField(field.Trim()))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (fields.Length == 0) throw new PdmRuleException("每个料品分类至少选择一个查重字段。");
        if (fields.Any(field => !DuplicateRuleFields.Contains(field)))
            throw new PdmRuleException("查重字段只支持名称、型号和品牌。");
        return new(categoryCode, fields);
    }

    private async Task<MaterialDuplicateRule> GetEffectiveDuplicateRuleAsync(MaterialCategory category, CancellationToken cancellationToken)
    {
        var saved = (await materials.GetMaterialDuplicateRulesAsync(cancellationToken))
            .FirstOrDefault(rule => string.Equals(rule.CategoryCode, category.Code, StringComparison.OrdinalIgnoreCase));
        return saved is null ? DefaultDuplicateRule(category) : NormalizeDuplicateRule(saved);
    }

    private async Task<IReadOnlyList<PdmMaterial>> FindDuplicateMaterialsAsync(
        string? name,
        string? specification,
        string? brand,
        MaterialDuplicateRule rule,
        Guid? excludeMaterialId,
        CancellationToken cancellationToken)
    {
        if (rule.Fields.Count == 0) return [];
        var values = rule.Fields.ToDictionary(
            field => field,
            field => DuplicateFieldValue(field, name, specification, brand)?.Trim(),
            StringComparer.OrdinalIgnoreCase);
        if (values.Values.Any(string.IsNullOrWhiteSpace)) return [];
        return (await materials.FindMaterialsByDuplicateFieldsAsync(name, specification, brand, rule.Fields, cancellationToken))
            .Where(candidate => excludeMaterialId is null || candidate.Id != excludeMaterialId.Value)
            .ToArray();
    }

    private static void ValidateDuplicateRuleValues(MaterialDuplicateRule rule, string? name, string? specification, string? brand)
    {
        var missing = rule.Fields
            .Where(field => string.IsNullOrWhiteSpace(DuplicateFieldValue(field, name, specification, brand)))
            .Select(DuplicateRuleFieldLabel)
            .ToArray();
        if (missing.Length > 0)
            throw new PdmRuleException($"当前分类查重字段不能为空：{string.Join('、', missing)}。");
    }

    private static PdmConflictException DuplicateConflict(MaterialDuplicateRule rule, IReadOnlyList<PdmMaterial> duplicates) =>
        new(DuplicateConflictMessage(rule, duplicates));

    private static string DuplicateConflictMessage(MaterialDuplicateRule rule, IReadOnlyList<PdmMaterial> duplicates) =>
        $"按全局查重规则（{DuplicateRuleDescription(rule)}）已存在料品：{string.Join("、", duplicates.Take(5).Select(DuplicateCandidateDescription))}。请直接复用现有料品；已停用料品请先启用后复用。";

    private static string DuplicateCandidateDescription(PdmMaterial material)
    {
        var status = material.IsArchived
            ? "已停用"
            : material.ApprovalStatus == MaterialApprovalStatus.Approved ? "已批准" : "待审核";
        return $"{material.MaterialCode}（分类 {material.CategoryCode ?? material.U9CategoryCode ?? "未分类"}，{status}）";
    }

    private static bool DuplicateRuleMatches(MaterialDuplicateRule rule, PdmMaterial left, PdmMaterial right) =>
        rule.Fields.Count > 0 && rule.Fields.All(field =>
            !string.IsNullOrWhiteSpace(DuplicateFieldValue(field, left.Name, left.Specification, left.Brand))
            && string.Equals(
                DuplicateFieldValue(field, left.Name, left.Specification, left.Brand)?.Trim(),
                DuplicateFieldValue(field, right.Name, right.Specification, right.Brand)?.Trim(),
                StringComparison.OrdinalIgnoreCase));

    private static string CanonicalDuplicateRuleField(string field) => field.ToUpperInvariant() switch
    {
        "NAME" => "Name",
        "SPECIFICATION" => "Specification",
        "BRAND" => "Brand",
        _ => field
    };

    private static string DuplicateRuleDescription(MaterialDuplicateRule rule) => string.Join('+', rule.Fields.Select(field => field switch
    {
        "Name" => "名称",
        "Specification" => "型号",
        "Brand" => "品牌",
        _ => field
    }));

    private static string DuplicateRuleFieldLabel(string field) => field switch
    {
        "Name" => "名称",
        "Specification" => "型号",
        "Brand" => "品牌",
        _ => field
    };

    private static string? DuplicateFieldValue(string field, string? name, string? specification, string? brand) => field switch
    {
        "Name" => name,
        "Specification" => specification,
        "Brand" => brand,
        _ => null
    };

    // 仅供单次列表查询复用。实际办理仍按当前账号、项目和节点重新校验。
    private sealed class ApprovalListChecks
    {
        public bool? LegacyAssigned { get; set; }
        public Dictionary<string, bool> Emergency { get; } = [];
    }

    public async Task<bool> IsEligibleForMaterialApprovalAsync(MaterialCodeApplication application, UserAccount? user, CancellationToken ct)
    {
        var company = application.CompanyId;
        if (company is null && application.RequestSnapshot is null && application.ProjectId != Guid.Empty)
            company = (await repository.FindProjectAsync(application.ProjectId, ct))?.OrganizationId;
        return WorkflowApprovalPolicy.EligibleInCompany(user, company);
    }

    private async Task<MaterialCodeApplication> WithApprovalCapabilitiesAsync(MaterialCodeApplication application, string actor,
        UserRole role, CancellationToken ct, bool businessInbox = false, ApprovalListChecks? checks = null,
        UserAccount? user = null)
    {
        if (application.BomHeaderKind is not null || application.Status != MaterialCodeApplicationStatus.Pending)
            return application with { CanDecide = false, CanEmergencyDecide = false };
        user ??= await repository.FindUserAsync(actor, ct);
        if (!await IsEligibleForMaterialApprovalAsync(application, user, ct))
            return application with { CanDecide = false, CanEmergencyDecide = false };
        var node = application.ApprovalWorkflow?.Nodes.OrderBy(item => item.Order).FirstOrDefault(item => item.Decision is null);
        var assigned = node?.CanSign(actor) == true;
        var authorization = TenantContext.Current?.Authorization ?? await repository.GetAuthorizationSettingsAsync(ct);
        bool CompanyAllows(string permission) => AuthorizationPolicy.GlobalAllows(authorization, user!, TenantContext.CompanyId ?? user!.CompanyId, permission);
        if (application.ApprovalWorkflow is null)
        {
            if (checks?.LegacyAssigned is bool existing) assigned = existing;
            else
            {
                var legacyRoles = (await repository.GetSystemSettingsAsync(ct)).MaterialCodeApproval.ApproverRoleCodes;
                assigned = CompanyAllows(PermissionCodes.MaterialManage)
                    && (CompanyAllows(PermissionCodes.MaterialCodeApprove) || CompanyAllows(PermissionCodes.ApprovalDecide))
                    && legacyRoles.Intersect(user!.EffectiveRoleCodes, StringComparer.OrdinalIgnoreCase).Any();
                if (checks is not null) checks.LegacyAssigned = assigned;
            }
        }
        var emergency = false;
        if (node is not null)
        {
            var roles = application.ApprovalWorkflow!.EmergencyRoleCodes;
            var key = JsonSerializer.Serialize(roles);
            if (checks is null || !checks.Emergency.TryGetValue(key, out emergency))
            {
                emergency = (roles is null || roles.Any(user!.HasRole))
                    && CompanyAllows(PermissionCodes.ApprovalEmergencySubstitute)
                    && (!businessInbox || await NotificationRecipientPolicy.CanReceiveAsync(repository, actor, ct));
                if (checks is not null) checks.Emergency[key] = emergency;
            }
        }
        return application with {
            CanDecide = assigned,
            CanEmergencyDecide = emergency
        };
    }

    public async Task<(MaterialCodeApplication Application, PdmMaterial? Material, MaterialSyncTask? Task)> DecideMaterialCodeApplicationAsync(Guid applicationId, long expectedRowVersion, bool approved, string? comment, string actor, UserRole role, CancellationToken cancellationToken, string? categoryCode = null, bool emergencySubstitute = false, string? emergencyReason = null, string? businessNote = null)
    {
        var application = await materials.FindMaterialCodeApplicationAsync(applicationId, cancellationToken) ?? throw new PdmNotFoundException("料号申请不存在。");
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(application.ProjectId, cancellationToken);
        application = await materials.FindMaterialCodeApplicationAsync(applicationId, cancellationToken) ?? throw new PdmNotFoundException("料号申请不存在。");
        if (application.BomHeaderKind is not null && application.BomItemId is null) throw new PdmRuleException("BOM表头料号由系统自动审批，不能人工批准或退回。");
        if (application.Status == MaterialCodeApplicationStatus.Withdrawn && application.DecisionComment == BomMaterialCodeApplicationRules.RemovedSourceReason)
            throw new PdmConflictException(BomMaterialCodeApplicationRules.RemovedSourceReason);
        if (application.Status != MaterialCodeApplicationStatus.Pending || application.RowVersion != expectedRowVersion) throw new PdmConflictException("料号申请或审批节点已变化，请刷新后重试。");
        var capability = await WithApprovalCapabilitiesAsync(application, actor, role, cancellationToken);
        MaterialCodeApprovalSnapshot? next = null;
        MaterialCodeApprovalNode? completed = null;
        if (application.ApprovalWorkflow is not null)
        {
            var node = application.ApprovalWorkflow.Nodes.OrderBy(item => item.Order).FirstOrDefault(item => item.Decision is null)
                ?? throw new PdmConflictException("审批节点已经处理，请刷新后重试。");
            if (emergencySubstitute)
            {
                if (!capability.CanEmergencyDecide) throw new UnauthorizedAccessException("当前用户不属于该审批流配置的紧急代批角色。");
                if (string.IsNullOrWhiteSpace(emergencyReason) || emergencyReason.Trim().Length > 500) throw new PdmRuleException("请填写紧急代批原因，最多500个字符。");
                comment = $"紧急代批：{emergencyReason.Trim()}";
            }
            else if (capability.CanDecide != true) throw new UnauthorizedAccessException("只能处理当前节点分配给自己的料号审批任务。");
            if (!approved && string.IsNullOrWhiteSpace(comment)) throw new PdmRuleException("退回料号申请时必须填写原因。");
            if (comment?.Trim().Length > 1000) throw new PdmRuleException("审批备注不能超过1000个字符。");
            var now = timeProvider.GetUtcNow();
            var notes = ApprovalNodeRules.CheckInput(node.Policy, node.NoteHistory, actor, approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected, comment, businessNote, now);
            var signatures = node.Signatures;
            var departments = node.Departments;
            bool parallelWaiting = false;
            if (departments.Count > 0)
            {
                var parallel = ApprovalNodeRules.Sign(new ApprovalGroup(node.Assignees, true, signatures) { Departments = departments, Policy = node.Policy },
                    actor, approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected, comment, now, emergencySubstitute, out parallelWaiting)!;
                departments = parallel.Departments; signatures = parallel.Signatures;
            }
            else if (approved && node.RequireAllApprovers)
            {
                if (!node.CanSign(actor)) throw new PdmRuleException("会签节点只能由尚未签署的处理人本人同意。");
                signatures = [.. signatures, new ApprovalSignature(actor, comment?.Trim(), now)];
            }
            var waitingForOthers = departments.Count > 0 ? parallelWaiting : approved && node.RequireAllApprovers && signatures.Count < node.Assignees.Count;
            var updatedNode = waitingForOthers ? node with { Departments = departments, NoteHistory = notes, Signatures = signatures }
                : node with { Departments = departments, NoteHistory = notes, Signatures = signatures, Decision = approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                    DecisionBy = actor, Comment = comment?.Trim(), DecidedAt = now, IsEmergencySubstitute = emergencySubstitute };
            if (updatedNode.Decision == ApprovalDecision.Approved) completed = updatedNode;
            next = application.ApprovalWorkflow with { Nodes = application.ApprovalWorkflow.Nodes.Select(item => item.Id == node.Id ? updatedNode : item).ToArray() };
            if (approved && next.Nodes.Any(item => item.Decision is null))
            {
                var advanced = await materials.AdvanceMaterialCodeApprovalAsync(applicationId, expectedRowVersion, next, cancellationToken);
                if (completed is not null) await ApprovalNodeCopies.NotifyAsync(repository, completed.CopyOnApproval, null, null, completed.Id, completed.Name, completed.DecidedAt, cancellationToken);
                var progress = waitingForOthers ? $"已签署（{signatures.Count}/{node.Assignees.Count}），等待其他处理人。" : "已通过，等待后续审批。";
                await AuditAsync(actor, emergencySubstitute ? "material-code.application.emergency" : "material-code.application.node.approve", applicationId, $"当前节点“{node.Name}”{progress}{comment}", cancellationToken);
                return (await WithApprovalCapabilitiesAsync(advanced, actor, role, cancellationToken), null, null);
            }
        }
        else if (businessNote is not null) throw new PdmRuleException("该审批节点未授权修改业务说明。");
        else if (emergencySubstitute || capability.CanDecide != true) throw new UnauthorizedAccessException("当前用户无权处理该料号申请。");
        var result = await DecideMaterialCodeApplicationCoreAsync(application, expectedRowVersion, approved, comment, actor, false, cancellationToken, categoryCode, next);
        if (completed is not null) await ApprovalNodeCopies.NotifyAsync(repository, completed.CopyOnApproval, null, null, completed.Id, completed.Name, completed.DecidedAt, cancellationToken);
        return (await WithApprovalCapabilitiesAsync(result.Application, actor, role, cancellationToken), result.Material, result.Task);
    }

    public async Task<MaterialCodeApplication> WithdrawMaterialCodeApplicationAsync(Guid applicationId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var application = await materials.FindMaterialCodeApplicationAsync(applicationId, cancellationToken)
            ?? throw new PdmNotFoundException("料号申请不存在。");
        using var projectGate = await BomMaterialCodeApplicationRules.EnterProjectAsync(application.ProjectId, cancellationToken);
        if (application.BomHeaderKind is not null || application.BomItemId is null)
            throw new PdmRuleException("只有BOM物料料号申请可以撤回。");
        if (!string.Equals(application.RequestedBy, actor, StringComparison.OrdinalIgnoreCase) && !await repository.HasUserPermissionAsync(actor, role, "material.application.manage-others", cancellationToken))
            throw new UnauthorizedAccessException("当前账号没有撤回他人料号申请的权限。");
        if (!await IsEligibleForMaterialApprovalAsync(application, await repository.FindUserAsync(actor, cancellationToken), cancellationToken))
            throw new UnauthorizedAccessException("当前账号无权处理此公司的料号申请。");
        if (application.Status != MaterialCodeApplicationStatus.Pending)
            throw new PdmRuleException("只有待审批的料号申请可以撤回。");
        var withdrawn = await materials.DecideMaterialCodeApplicationAsync(applicationId, expectedRowVersion,
            MaterialCodeApplicationStatus.Withdrawn, actor, "申请人撤回", null, null, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material-code.application.withdraw", withdrawn.Id, $"撤回标准件料号申请：BOM {withdrawn.BomItemId}", cancellationToken);
        return withdrawn;
    }

    public async Task<IReadOnlyList<(MaterialCodeApplication Application, PdmMaterial? Material, MaterialSyncTask? Task)>>
        AutomaticallyApproveBomHeaderApplicationsAsync(
            IReadOnlyList<(Guid ApplicationId, long ExpectedRowVersion)> requests,
            string actor,
            CancellationToken cancellationToken)
    {
        var pending = new List<(MaterialCodeApplication Application, long ExpectedRowVersion, PdmMaterial Material)>();
        foreach (var request in requests.DistinctBy(item => item.ApplicationId))
        {
            var application = await materials.FindMaterialCodeApplicationAsync(request.ApplicationId, cancellationToken)
                ?? throw new PdmNotFoundException("BOM料号申请不存在。");
            if (application.BomHeaderKind is null)
                throw new PdmRuleException("自动批准仅适用于项目多级BOM表头料号。");
            if (application.Status != MaterialCodeApplicationStatus.Pending)
                throw new PdmRuleException("BOM料号申请状态已经变化，请刷新后重试。");
            if (application.MaterialId is not Guid materialId)
                throw new PdmRuleException("BOM料号申请未关联料品草稿，无法自动批准。");
            var material = await materials.FindMaterialAsync(materialId, cancellationToken)
                ?? throw new PdmNotFoundException("BOM料号申请对应的料品草稿不存在。");
            pending.Add((application, request.ExpectedRowVersion, material));
        }

        var synchronizedScopes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var material in pending.Select(item => item.Material)
                     .Where(material => material.ApprovalStatus == MaterialApprovalStatus.Draft && !material.U9SyncConfirmed))
        {
            var category = await RequireCreatableCategoryAsync(material.CategoryCode, material.Kind, cancellationToken);
            if (synchronizedScopes.Add(category.CounterScope))
            {
                try { await SynchronizeCategoryCounterFromU9Async(category, actor, cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception) { throw new PdmRuleException($"步骤：查询U9C分类 {category.Code} 最新料号；{exception.Message}"); }
            }
        }

        var results = new List<(MaterialCodeApplication Application, PdmMaterial? Material, MaterialSyncTask? Task)>(pending.Count);
        foreach (var item in pending)
        {
            try
            {
                results.Add(await DecideMaterialCodeApplicationCoreAsync(
                item.Application,
                item.ExpectedRowVersion,
                true,
                "系统自动批准并同步U9C",
                actor,
                true,
                cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception exception) { throw new PdmRuleException($"步骤：自动批准 {item.Application.BomHeaderKind} 并准备同步任务；{exception.Message}"); }
        }
        return results;
    }

    private async Task<(MaterialCodeApplication Application, PdmMaterial? Material, MaterialSyncTask? Task)> DecideMaterialCodeApplicationCoreAsync(
        MaterialCodeApplication application,
        long expectedRowVersion,
        bool approved,
        string? comment,
        string actor,
        bool automaticBomHeaderApproval,
        CancellationToken cancellationToken,
        string? categoryCode = null, MaterialCodeApprovalSnapshot? approvalWorkflow = null)
    {
        var normalizedComment = comment?.Trim();
        if (!approved && string.IsNullOrWhiteSpace(normalizedComment))
            throw new PdmRuleException("不批准料号申请时必须填写原因。");
        if (normalizedComment?.Length > 1000)
            throw new PdmRuleException("审批备注不能超过1000个字符。");
        if (!approved)
        {
            var decidedAt = timeProvider.GetUtcNow();
            var rejected = await materials.DecideMaterialCodeApplicationAsync(application.Id, expectedRowVersion, MaterialCodeApplicationStatus.Rejected,
                actor, normalizedComment, null, null, decidedAt, cancellationToken, approvalWorkflow);
            await repository.CreateUserNotificationsAsync([new UserNotification(
                Guid.NewGuid(), application.RequestedBy, "MaterialCodeApplicationRejected", "料号申请已退回",
                $"{application.ApplicationName ?? application.BomItemName ?? "料号申请"} 被 {actor} 退回：{normalizedComment}",
                application.BomHeaderKind is null ? null : application.ProjectId, null, $"material-code-application:{application.Id:N}:rejected:v{rejected.RowVersion}", decidedAt, null)], cancellationToken);
            await AuditAsync(actor, "material-code.application.reject", rejected.Id, rejected.DecisionComment ?? "退回", cancellationToken);
            return (rejected, null, null);
        }

        if (application.BomHeaderKind is not null)
        {
            if (application.MaterialId is not Guid headerMaterialId)
                throw new PdmRuleException("BOM料号申请未关联料品草稿，无法批准。");
            var headerMaterial = await materials.FindMaterialAsync(headerMaterialId, cancellationToken)
                ?? throw new PdmNotFoundException("BOM料号申请对应的料品草稿不存在。");
            MaterialSyncTask? syncTask = null;
            if (headerMaterial.ApprovalStatus == MaterialApprovalStatus.Draft)
                (headerMaterial, syncTask) = await ApproveCoreAsync(
                    headerMaterial.Id, headerMaterial.RowVersion, actor, cancellationToken,
                    reserveCodeAtApproval: true, automaticApproval: automaticBomHeaderApproval, headerKind: application.BomHeaderKind);
            else if (!headerMaterial.U9SyncConfirmed)
                syncTask = (await materials.ListSyncTasksAsync(cancellationToken))
                    .FirstOrDefault(task => task.MaterialId == headerMaterial.Id && task.Status == MaterialSyncStatus.PreviewReady);
            var approvedHeader = await materials.DecideMaterialCodeApplicationAsync(
                application.Id, expectedRowVersion, MaterialCodeApplicationStatus.Approved,
                actor, normalizedComment, headerMaterial.Id, headerMaterial.MaterialCode, timeProvider.GetUtcNow(), cancellationToken, approvalWorkflow);
            await AuditAsync(actor,
                automaticBomHeaderApproval ? "bom.header.application.auto-approve" : "bom.header.application.approve",
                approvedHeader.Id,
                automaticBomHeaderApproval
                    ? $"系统自动批准{application.BomHeaderKind}料号并进入U9C同步：{headerMaterial.MaterialCode}"
                    : $"批准{application.BomHeaderKind}料号申请：{headerMaterial.MaterialCode}",
                cancellationToken);
            return (approvedHeader, headerMaterial, syncTask);
        }

        if (application.BomItemId is not Guid bomItemId)
            throw new PdmRuleException("料号申请未关联BOM物料。");
        var current = await repository.FindBomItemAsync(application.ProjectId, bomItemId, cancellationToken);
        var snapshot = application.RequestSnapshot ?? (current is null ? null : MaterialCodeRequestSnapshot.Capture(current))
            ?? throw new PdmRuleException("该历史申请没有保存料品资料，请在料品主档重新申请。");
        var item = snapshot.AsMaterialSource(application.ProjectId, bomItemId);
        if (item.Kind is not (BomKind.Standard or BomKind.Electrical)) throw new PdmRuleException("只有标准件和电气件使用料号申请审批。");
        BomMaterialCodeWriteback? writeback = null;
        if (current is { EngineeringKitReferenceId: null, IsPendingRemoval: false, IsPendingClassification: false, IsManualUnmatched: false }
            && !BomMaterialCodeApplicationRules.IsRemoved(current) && snapshot == MaterialCodeRequestSnapshot.Capture(current)
            && await repository.FindProjectAsync(application.ProjectId, cancellationToken) is { IsActive: true }
            && !(await repository.ListActiveBomLocksAsync(application.ProjectId, cancellationToken)).Any(locked => locked.Contains(current)))
            writeback = new(current, repository);
        var material = await CreateFromBomCoreAsync(item, actor, cancellationToken, categoryCode,
            deferSourceLink: true, detached: writeback is null);
        MaterialSyncTask? materialSyncTask = null;
        if (material.ApprovalStatus == MaterialApprovalStatus.Draft)
            (material, materialSyncTask) = await ApproveCoreAsync(material.Id, material.RowVersion, actor, cancellationToken,
                materialCodeApplicationId: application.Id, standardizationApproval: true);
        else if (!material.U9SyncConfirmed)
            materialSyncTask = (await materials.ListSyncTasksAsync(cancellationToken))
                .FirstOrDefault(task => task.MaterialId == material.Id && task.Status == MaterialSyncStatus.PreviewReady);
        var decided = await materials.DecideMaterialCodeApplicationAsync(application.Id, expectedRowVersion, MaterialCodeApplicationStatus.Approved,
            actor, normalizedComment, material.Id, material.MaterialCode, timeProvider.GetUtcNow(), cancellationToken, approvalWorkflow, writeback);
        await AuditAsync(actor, "material-code.application.approve", decided.Id,
            $"批准料号 {material.MaterialCode}，来源行 {item.Id}，{(writeback is null ? "来源仅保留追溯" : "已回填原BOM")}", cancellationToken);
        return (decided, material, materialSyncTask);
    }

    public async Task<IReadOnlyList<PdmMaterial>> EnsureNonStandardMaterialsAsync(Guid projectId, IReadOnlyList<Guid> bomItemIds, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.ApprovalDecide, cancellationToken);
        var result = new List<PdmMaterial>();
        foreach (var itemId in bomItemIds.Distinct())
        {
            var item = await repository.FindBomItemAsync(projectId, itemId, cancellationToken)
                ?? throw new PdmNotFoundException("非标件BOM物料不存在。");
            if (item.Kind != BomKind.NonStandard) throw new PdmRuleException("自动生成料号只适用于非标件BOM。");
            result.Add(await EnsureNonStandardMaterialAsync(item, actor, cancellationToken));
        }
        return result;
    }

    // No user-facing operation calls this path. The persisted final decisions authorize processing only this release's frozen rows.
    internal async Task<PdmMaterial> PrepareApprovedReleaseMaterialAsync(ReleasePackage package, BomItem item, string actor, CancellationToken ct)
    {
        if (package.State != ReleasePackageState.Publishing || !HasApprovedReleaseDecision(package, actor))
            throw new UnauthorizedAccessException("发布包尚无完整批准记录，不能自动准备非标件料号。");
        var frozen = package.NonStandardBomSnapshot.FirstOrDefault(row => row.Id == item.Id && row.Kind == BomKind.NonStandard);
        if (item.ProjectId != package.ProjectId || item.Kind != BomKind.NonStandard || frozen is null
            || package.SelectedBomItemIds.Count > 0 && !package.SelectedBomItemIds.Contains(item.Id))
            throw new PdmConflictException("该非标件不在已批准的冻结发布范围内。");
        RequireBomMaterialSource(item);
        if (IsMaterialCopy(frozen) != IsMaterialCopy(item)
            || frozen.CopiedFromBomItemId.HasValue && (frozen.ProjectId != item.ProjectId || frozen.SourceDocumentId != item.SourceDocumentId
                || frozen.CopiedFromBomItemId != item.CopiedFromBomItemId || frozen.CopiedFromReleasePackageId != item.CopiedFromReleasePackageId
                || !SameManufacturingProcess(frozen, item)))
            throw new PdmConflictException("非标件副本与冻结的来源或工艺不一致，请重新核对发布范围。");
        return await EnsureNonStandardMaterialAsync(frozen, actor, ct, package.Id);
    }

    internal static bool HasApprovedReleaseDecision(ReleasePackage package, string actor) =>
        package.ApprovalTasks.Count > 0
        && package.ApprovalTasks.All(task => task.ReleasePackageId == package.Id && task.Decision == ApprovalDecision.Approved && task.DecidedAt.HasValue)
        && package.ApprovalTasks.MaxBy(task => task.StepOrder)?.DecisionBy?.Equals(actor, StringComparison.OrdinalIgnoreCase) == true;

    private async Task<PdmMaterial> EnsureNonStandardMaterialAsync(BomItem item, string actor, CancellationToken ct, Guid? releasePackageId = null)
    {
        var isCopy = IsMaterialCopy(item);
        using var projectGate = isCopy && releasePackageId.HasValue
            ? await BomMaterialCodeApplicationRules.EnterProjectAsync(item.ProjectId, ct) : null;
        var material = await CreateFromBomCoreAsync(item, actor, ct, releasePackageId: releasePackageId);
        if (material.IsArchived) throw new PdmRuleException($"料品 {material.MaterialCode} 已停用，请启用后复用或改用有效料品。");
        if (material.ApprovalStatus == MaterialApprovalStatus.Draft)
            (material, _) = await ApproveCoreAsync(material.Id, material.RowVersion, actor, ct, releasePackageId: releasePackageId,
                approvedCopy: isCopy ? item : null);
        return material;
    }

    internal async Task<IReadOnlyDictionary<Guid, string>> ReadReleaseMaterialIssuesAsync(IEnumerable<BomItem> rows, CancellationToken ct)
    {
        var issues = new Dictionary<Guid, string>();
        MaterialCategory? defaultCategory = null;
        var categories = new Dictionary<string, MaterialCategory>(StringComparer.OrdinalIgnoreCase);
        var rules = new Dictionary<string, MaterialDuplicateRule>(StringComparer.OrdinalIgnoreCase);
        var duplicatesByCategory = new Dictionary<string, Dictionary<string, IReadOnlyList<PdmMaterial>>>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in rows.Where(item => item.Kind == BomKind.NonStandard).DistinctBy(item => item.Id))
        {
            try
            {
                RequireBomMaterialSource(item);
                var existing = await materials.FindMaterialBySourceBomItemAsync(item.Id, ct);
                var isCopy = IsMaterialCopy(item);
                if (isCopy) RequireCopyMaterial(item, existing);
                if (existing?.IsArchived == true)
                    throw new PdmRuleException($"已关联料品 {existing.MaterialCode} 已停用，请启用后复用或改用有效料品。");
                if (existing?.ApprovalStatus == MaterialApprovalStatus.Approved) continue;

                MaterialCategory category;
                if (existing is null)
                    category = defaultCategory ??= await RequireCreatableCategoryAsync(null, MaterialKind.NonStandard, ct, allowCategoryKindOverride: true);
                else if (!categories.TryGetValue(existing.CategoryCode ?? string.Empty, out category!))
                {
                    category = await RequireCreatableCategoryAsync(existing.CategoryCode, existing.Kind, ct);
                    categories[existing.CategoryCode ?? string.Empty] = category;
                }
                var draft = existing ?? BuildBomMaterialDraft(item, category, MaterialKind.NonStandard, "", timeProvider.GetUtcNow());
                if (!rules.TryGetValue(category.Code, out var rule))
                {
                    rules[category.Code] = rule = await GetEffectiveDuplicateRuleAsync(category, ct);
                    duplicatesByCategory[category.Code] = new(StringComparer.OrdinalIgnoreCase);
                }
                ValidateDuplicateRuleValues(rule, draft.Name, draft.Specification, draft.Brand);
                if (!isCopy)
                {
                    var duplicates = (await FindBomMaterialDuplicatesAsync(item with { Name = draft.Name, Specification = draft.Specification, Brand = draft.Brand },
                        rule, duplicatesByCategory[category.Code], ct)).Where(candidate => candidate.Id != existing?.Id).ToArray();
                    if (existing is null && ReusableBomMaterial(duplicates) is not null) continue;
                    if (duplicates.Length > 0) throw DuplicateConflict(rule, duplicates);
                }
                ValidateMaterialApprovalFields(draft);
                _ = U9MaterialPayloadFactory.ResolveUnitCode(draft.UnitCode);
                ValidateSupplyMode(draft, new(draft.Kind, category.Code, category.Name, category.DefaultSupplyMode, category.AllowCreate, category.UpdatedBy, category.UpdatedAt));
            }
            catch (PdmRuleException exception) { issues[item.Id] = exception.Message; }
            catch (PdmConflictException exception) { issues[item.Id] = exception.Message; }
        }
        return issues;
    }

    public async Task<PdmMaterial> CreateAsync(SaveMaterialCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var created = await CreateWithApprovalPolicyAsync(command, actor, role, cancellationToken);
        return created.Material;
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask? Task)> CreateWithApprovalPolicyAsync(
        SaveMaterialCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialApply, PermissionCodes.MaterialManage], cancellationToken);
        var brand = brandCatalog is null ? new MaterialBrandSelection(command.Brand, false)
            : await brandCatalog.ResolveAsync(command.Brand, null, true, cancellationToken);
        command = command with { Brand = brand.Name };
        var category = await RequireCreatableCategoryAsync(command.CategoryCode, command.Kind, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var normalized = Normalize(Guid.NewGuid(), command, null, actor, now, category.Code);
        var duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
        ValidateDuplicateRuleValues(duplicateRule, normalized.Name, normalized.Specification, normalized.Brand);
        var duplicates = await FindDuplicateMaterialsAsync(normalized.Name, normalized.Specification, normalized.Brand, duplicateRule, null, cancellationToken);
        if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);
        var requiresApproval = brand.NeedsApproval || await RequiresApprovalAsync(category.Code, cancellationToken);
        if (!requiresApproval)
        {
            ValidateForApproval(normalized with { MaterialCode = "PDM-AUTO-APPROVAL" });
            ValidateSupplyMode(normalized, new MaterialCategoryRule(
                normalized.Kind, category.Code, category.Name, category.DefaultSupplyMode,
                category.AllowCreate, category.UpdatedBy, category.UpdatedAt));
        }
        var reservation = await ReserveAvailableMaterialCodeAsync(category, normalized.UnitCode, cancellationToken);
        var material = normalized with { MaterialCode = reservation.Code };
        var saved = await materials.CreateMaterialAsync(material, category, cancellationToken);
        var numberingBasis = reservation.CalibratedFromU9
            ? $"按U9C当前最新料号 {reservation.BaselineMaterialCode ?? "无"} 校准后向后生成"
            : $"按PLM分类流水 {reservation.BaselineMaterialCode ?? "无"} 向后生成";
        await AuditAsync(actor, "material.create", saved.Id,
            $"创建物料主档：{saved.MaterialCode} · {saved.Name}；{numberingBasis}。", cancellationToken);
        if (requiresApproval) return (saved, null);
        var approved = await ApproveCoreAsync(saved.Id, saved.RowVersion, actor, cancellationToken, automaticApproval: true);
        return (approved.Material, approved.Task);
    }

    public async Task<PdmMaterial> CreateApplicationDraftAsync(SaveMaterialCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        if (brandCatalog is not null) command = command with { Brand = await brandCatalog.NormalizeAsync(command.Brand, null, cancellationToken) };
        return await CreateApplicationDraftCoreAsync(command, actor, cancellationToken);
    }

    // 仅由 BOM 表头服务在按项目核验申请权限或发布获批后调用。
    internal Task<PdmMaterial> CreateAuthorizedBomHeaderDraftAsync(
        SaveMaterialCommand command,
        ProjectBomHeaderKind kind,
        string actor,
        CancellationToken cancellationToken) =>
        CreateApplicationDraftCoreAsync(command, actor, cancellationToken, kind);

    // 项目号写入规格。名称可能相同，项目更名也不能使同一类型的表头再次取号。
    private async Task CheckBomHeaderDuplicateAsync(PdmMaterial material, ProjectBomHeaderKind kind, CancellationToken ct)
    {
        var code = Required(material.Specification, "BOM 所属项目号");
        var candidates = await materials.FindMaterialsByDuplicateFieldsAsync(null, code, null, ["Specification"], ct);
        var duplicate = candidates.FirstOrDefault(candidate => candidate.Id != material.Id &&
            ((candidate.CategoryCode ?? candidate.U9CategoryCode) switch
            {
                "0301" or "0302" => kind == ProjectBomHeaderKind.Master,
                "0201" => HistoricalBomService.CollectionKind(candidate.Name, code) == kind,
                _ => false
            }));
        if (duplicate is not null)
            throw new PdmConflictException($"{code} 的{BomHeaderService.KindLabel(kind)}已有料品或在途申请，请核对原料号和绑定。");
    }

    private async Task<PdmMaterial> CreateApplicationDraftCoreAsync(
        SaveMaterialCommand command,
        string actor,
        CancellationToken cancellationToken,
        ProjectBomHeaderKind? headerKind = null)
    {
        var category = await RequireCreatableCategoryAsync(command.CategoryCode, command.Kind, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var materialId = Guid.NewGuid();
        var normalized = Normalize(materialId, command, null, actor, now, category.Code);
        if (headerKind is { } kind)
            await CheckBomHeaderDuplicateAsync(normalized, kind, cancellationToken);
        else
        {
            var duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
            ValidateDuplicateRuleValues(duplicateRule, normalized.Name, normalized.Specification, normalized.Brand);
            var duplicates = await FindDuplicateMaterialsAsync(normalized.Name, normalized.Specification, normalized.Brand, duplicateRule, null, cancellationToken);
            if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);
        }
        var material = normalized with { MaterialCode = $"{PendingApplicationCodePrefix}{materialId:N}" };
        var saved = await materials.CreateMaterialAsync(material, category, cancellationToken);
        await AuditAsync(actor, "material.application-draft.create", saved.Id,
            $"创建待审批料品草稿：{saved.Name}；审批前未查询或预留U9C正式料号。", cancellationToken);
        return saved;
    }

    public async Task<PdmMaterial> UpdateAsync(Guid materialId, SaveMaterialCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing.IsArchived) throw new PdmRuleException("已归档料品不能修改。");
        if (existing.ApprovalStatus != MaterialApprovalStatus.Draft) throw new PdmRuleException("已批准物料不可直接修改，请通过后续变更流程处理。");
        if (command.ExpectedRowVersion is null) throw new PdmRuleException("更新物料必须提供数据版本。");
        if (brandCatalog is not null) command = command with { Brand = (await brandCatalog.ResolveAsync(command.Brand, existing.Brand, true, cancellationToken)).Name };
        var category = await RequireCreatableCategoryAsync(command.CategoryCode ?? existing.CategoryCode, command.Kind, cancellationToken);
        var updated = Normalize(materialId, command, existing, actor, timeProvider.GetUtcNow(), category.Code);
        var duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
        ValidateDuplicateRuleValues(duplicateRule, updated.Name, updated.Specification, updated.Brand);
        var duplicates = await FindDuplicateMaterialsAsync(updated.Name, updated.Specification, updated.Brand, duplicateRule, materialId, cancellationToken);
        if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);
        var saved = await materials.UpdateMaterialAsync(updated, command.ExpectedRowVersion.Value, cancellationToken);
        await AuditAsync(actor, "material.update", saved.Id, $"更新物料主档：{saved.MaterialCode} · {saved.Name}", cancellationToken);
        return saved;
    }

    public async Task<PdmMaterial> CreateFromBomAsync(CreateMaterialFromBomCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, command.ProjectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        var item = await repository.FindBomItemAsync(command.ProjectId, command.BomItemId, cancellationToken)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        await RequireBomKindEditAsync(command.ProjectId, item.Kind, actor, role, cancellationToken);
        return await CreateFromBomCoreAsync(item, actor, cancellationToken);
    }

    private static void RequireBomMaterialSource(BomItem item)
    {
        if (item.IsPendingClassification || item.IsManualUnmatched || item.IsPendingRemoval || BomMaterialCodeApplicationRules.IsRemoved(item))
            throw new PdmRuleException("该BOM物料仍有待处理状态，不能创建物料主档。");
        EnsureMaterialCodeRequiredFields(item);
    }

    private async Task<PdmMaterial> CreateFromBomCoreAsync(BomItem item, string actor, CancellationToken cancellationToken,
        string? categoryCode = null, Guid? releasePackageId = null, bool deferSourceLink = false, bool detached = false)
    {
        RequireBomMaterialSource(item);
        var isCopy = IsMaterialCopy(item);
        if (isCopy && !releasePackageId.HasValue) throw new PdmRuleException("非标件副本仅能在发布终审通过后生成独立料号。");
        var existing = detached ? null : await materials.FindMaterialBySourceBomItemAsync(item.Id, cancellationToken);
        if (isCopy) RequireCopyMaterial(item, existing);
        if (existing is not null)
        {
            if (existing.IsArchived) throw new PdmRuleException($"已关联料品 {existing.MaterialCode} 已停用，请启用后复用或改用有效料品。");
            if (!deferSourceLink) await materials.LinkBomItemAsync(item.Id, existing.Id, actor, timeProvider.GetUtcNow(), cancellationToken);
            return existing;
        }

        var kind = item.Kind switch
        {
            BomKind.Electrical => MaterialKind.Electrical,
            BomKind.Standard => MaterialKind.Standard,
            BomKind.NonStandard => MaterialKind.NonStandard,
            _ => throw new PdmRuleException("机械BOM物料必须先明确分类为标准件、非标件或电气件。")
        };
        var rule = await RequireEnabledCategoryRuleAsync(kind, cancellationToken);
        var category = await RequireCreatableCategoryAsync(categoryCode ?? rule.U9CategoryCode, kind, cancellationToken, allowCategoryKindOverride: true);
        var now = timeProvider.GetUtcNow();
        var normalized = BuildBomMaterialDraft(item, category, kind, actor, now);
        if (detached) normalized = normalized with { SourceBomItemId = null };
        var duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
        ValidateDuplicateRuleValues(duplicateRule, normalized.Name, normalized.Specification, normalized.Brand);
        IReadOnlyList<PdmMaterial> duplicates = isCopy ? [] :
            await FindDuplicateMaterialsAsync(normalized.Name, normalized.Specification, normalized.Brand, duplicateRule, null, cancellationToken);
        if (ReusableBomMaterial(duplicates) is { } reusable)
        {
            if (!deferSourceLink) await materials.LinkBomItemAsync(item.Id, reusable.Id, actor, now, cancellationToken);
            await AuditAsync(actor, "material.reuse-from-bom", reusable.Id,
                $"按全局查重规则复用料品：{item.Id} → {reusable.MaterialCode}", cancellationToken);
            return reusable;
        }
        if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);
        var reservation = await ReserveAvailableMaterialCodeAsync(category, normalized.UnitCode, cancellationToken);
        var material = normalized with { Id = isCopy ? CopyMaterialId(item.Id) : normalized.Id, MaterialCode = reservation.Code };
        PdmMaterial saved;
        try { saved = await materials.CreateMaterialAsync(material, category, cancellationToken); }
        catch (PdmConflictException) when (isCopy)
        {
            // A different API process may have inserted the same draft before the BOM link was committed.
            var concurrent = await materials.FindMaterialAsync(material.Id, cancellationToken);
            if (concurrent is null) throw;
            RequireCopyMaterial(item, concurrent);
            saved = concurrent;
        }
        if (!deferSourceLink) await materials.LinkBomItemAsync(item.Id, saved.Id, actor, now, cancellationToken);
        await AuditAsync(actor, "material.create-from-bom", saved.Id, $"从BOM创建物料主档：{saved.MaterialCode} · {saved.Name}", cancellationToken);
        return saved;
    }

    private static PdmMaterial? ReusableBomMaterial(IReadOnlyList<PdmMaterial> duplicates) =>
        duplicates.Count == 1 && duplicates[0] is { ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false } available ? available : null;

    private static PdmMaterial BuildBomMaterialDraft(BomItem item, MaterialCategory category, MaterialKind kind, string actor, DateTimeOffset now)
    {
        var materialKind = category.PdmKind ?? kind;
        decimal? weight = decimal.TryParse(item.Weight, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedWeight)
            ? parsedWeight == 0m ? null : parsedWeight
            : null;
        return Normalize(Guid.NewGuid(), new SaveMaterialCommand(
            item.DrawingNumber,
            item.Name,
            materialKind,
            category.DefaultSupplyMode,
            U9UnitCatalog.NormalizeBomUnit(item.Unit),
            item.Specification,
            item.Material,
            item.Remark,
            item.Brand,
            item.SurfaceTreatment,
            weight,
            weight is null ? null : "kg",
            CategoryCode: category.Code), null, actor, now, category.Code) with { SourceBomItemId = item.Id };
    }

    public async Task<MaterialImportPreview> PreviewImportAsync(
        IReadOnlyList<MaterialImportRowCommand> rows,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialApply, PermissionCodes.MaterialManage], cancellationToken);
        var validated = await ValidateImportRowsAsync(rows, actor, cancellationToken);
        var previews = validated.Select(item => new MaterialImportRowPreview(
            item.Command.RowNumber, item.Command.CategoryCode, item.Command.Name, item.Command.UnitCode,
            item.Command.Specification, item.Errors)).ToArray();
        return new(rows.Count, previews.Count(item => item.Errors.Count == 0), previews.Count(item => item.Errors.Count > 0), previews);
    }

    public async Task<MaterialImportResult> ImportAsync(
        IReadOnlyList<MaterialImportRowCommand> rows,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAnyPermissionAsync(actor, role, [PermissionCodes.MaterialApply, PermissionCodes.MaterialManage], cancellationToken);
        var validated = await ValidateImportRowsAsync(rows, actor, cancellationToken);
        var invalid = validated.Where(item => item.Errors.Count > 0).ToArray();
        if (invalid.Length > 0)
            throw new PdmRuleException($"Excel仍有 {invalid.Length} 行校验错误，请重新预检。{string.Join("；", invalid.Take(5).Select(item => $"第{item.Command.RowNumber}行：{string.Join("、", item.Errors)}"))}");

        var creations = new List<MaterialCreation>(validated.Count);
        foreach (var item in validated)
        {
            var reservation = await ReserveAvailableMaterialCodeAsync(item.Category!, item.Material!.UnitCode, cancellationToken);
            creations.Add(new(item.Material with { MaterialCode = reservation.Code }, item.Category!));
        }
        var saved = await materials.CreateMaterialsAsync(creations, cancellationToken);
        var results = saved.ToArray();
        var tasks = new List<MaterialSyncTask>();
        for (var index = 0; index < results.Length; index++)
        {
            if (validated[index].RequiresApproval) continue;
            var approved = await ApproveCoreAsync(results[index].Id, results[index].RowVersion, actor, cancellationToken, automaticApproval: true);
            results[index] = approved.Material;
            tasks.Add(approved.Task);
        }
        await AuditAsync(actor, "material.batch-import", Guid.NewGuid(),
            $"Excel批量新增料品：{results.Length} 项；免审自动生效 {tasks.Count} 项，待人工审核 {results.Length - tasks.Count} 项。", cancellationToken);
        return new(results.Length, results, tasks);
    }

    private async Task<IReadOnlyList<ValidatedImportRow>> ValidateImportRowsAsync(
        IReadOnlyList<MaterialImportRowCommand> rows,
        string actor,
        CancellationToken cancellationToken)
    {
        if (rows.Count == 0) throw new PdmRuleException("Excel没有可导入的数据行。");
        if (rows.Count > 1000) throw new PdmRuleException("单次最多导入1000行料品。");
        var now = timeProvider.GetUtcNow();
        var savedApprovalRules = (await materials.GetMaterialApprovalRulesAsync(cancellationToken))
            .ToDictionary(rule => rule.CategoryCode, StringComparer.OrdinalIgnoreCase);
        var validated = new List<ValidatedImportRow>(rows.Count);
        foreach (var command in rows)
        {
            var errors = new List<string>();
            MaterialCategory? category = null;
            PdmMaterial? material = null;
            MaterialDuplicateRule? duplicateRule = null;
            var requiresApproval = true;
            try
            {
                if (string.IsNullOrWhiteSpace(command.Specification)) errors.Add("规格型号不能为空");
                category = await RequireCreatableCategoryAsync(command.CategoryCode, MaterialKind.Standard, cancellationToken, allowCategoryKindOverride: true);
                if (category.PdmKind is null) errors.Add("分类未配置PLM业务分类");
                var kind = category.PdmKind ?? MaterialKind.Standard;
                var save = new SaveMaterialCommand(null, command.Name, kind, category.DefaultSupplyMode, U9UnitCatalog.NormalizeBomUnit(command.UnitCode),
                    command.Specification, command.Material, command.Remark, command.Brand, command.SurfaceTreatment,
                    command.Weight, command.WeightUnit, CategoryCode: category.Code, PurchaseLink: command.PurchaseLink,
                    SelectionAdvice: command.SelectionAdvice, ReferencePrice: command.ReferencePrice, Model3DLink: command.Model3DLink,
                    DocumentLink: command.DocumentLink, IsRecommended: command.IsRecommended);
                if (brandCatalog is not null) save = save with { Brand = await brandCatalog.NormalizeAsync(save.Brand, null, cancellationToken) };
                material = Normalize(Guid.NewGuid(), save, null, actor, now, category.Code);
                requiresApproval = savedApprovalRules.TryGetValue(category.Code, out var approvalRule)
                    ? approvalRule.RequiresApproval
                    : DefaultApprovalRule(category.Code).RequiresApproval;
                if (!requiresApproval)
                {
                    ValidateForApproval(material with { MaterialCode = "PDM-AUTO-APPROVAL" });
                    ValidateSupplyMode(material, new MaterialCategoryRule(
                        material.Kind, category.Code, category.Name, category.DefaultSupplyMode,
                        category.AllowCreate, category.UpdatedBy, category.UpdatedAt));
                }
                duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
                ValidateDuplicateRuleValues(duplicateRule, material.Name, material.Specification, material.Brand);
                var duplicates = await FindDuplicateMaterialsAsync(material.Name, material.Specification, material.Brand, duplicateRule, null, cancellationToken);
                if (duplicates.Count > 0) errors.Add(DuplicateConflict(duplicateRule, duplicates).Message);
            }
            catch (InvalidOperationException error) { errors.Add(error.Message); }

            if (material is not null && duplicateRule is not null && errors.Count == 0)
            {
                var matching = validated.FirstOrDefault(previous => previous.Errors.Count == 0
                    && previous.Material is not null
                    && previous.DuplicateRule is not null
                    && (DuplicateRuleMatches(duplicateRule, material, previous.Material)
                        || DuplicateRuleMatches(previous.DuplicateRule, previous.Material, material)));
                if (matching is not null) errors.Add($"与Excel第{matching.Command.RowNumber}行全局重复");
            }
            validated.Add(new(command, category, material, duplicateRule, errors, requiresApproval));
        }
        return validated;
    }

    private sealed record ValidatedImportRow(
        MaterialImportRowCommand Command,
        MaterialCategory? Category,
        PdmMaterial? Material,
        MaterialDuplicateRule? DuplicateRule,
        IReadOnlyList<string> Errors,
        bool RequiresApproval);

    private static void EnsureMaterialCodeRequiredFields(BomItem item)
    {
        IReadOnlyList<string> requiredFields = item.Kind switch
        {
            BomKind.Standard or BomKind.Electrical =>
                [BomValidationFieldCatalog.Name, BomValidationFieldCatalog.Specification, BomValidationFieldCatalog.Brand],
            BomKind.NonStandard =>
                [BomValidationFieldCatalog.Name, BomValidationFieldCatalog.Specification],
            _ => []
        };
        if (requiredFields.Count == 0) return;

        var missingFields = BomValidationFieldCatalog.MissingFields(item, requiredFields);
        if (missingFields.Count == 0) return;

        var kindLabel = item.Kind switch
        {
            BomKind.Standard => "标准件",
            BomKind.Electrical => "电气件",
            BomKind.NonStandard => "非标件",
            _ => "BOM物料"
        };
        var itemLabel = string.IsNullOrWhiteSpace(item.Name) ? $"第 {item.Sequence} 行" : $"“{item.Name.Trim()}”";
        throw new PdmRuleException(
            $"{kindLabel}料号申请前必须补全{string.Join("、", requiredFields.Select(BomValidationFieldCatalog.Label))}；" +
            $"{itemLabel}缺少：{string.Join("、", missingFields.Select(BomValidationFieldCatalog.Label))}。");
    }

    private async Task<MaterialCodeReservation> ReserveAvailableMaterialCodeAsync(
        MaterialCategory category,
        string unitCode,
        CancellationToken cancellationToken)
    {
        _ = U9MaterialPayloadFactory.ResolveUnitCode(unitCode);
        var startSequence = await materials.GetMaterialCodeStartSequenceAsync(cancellationToken);
        var minimumCurrentSequence = Math.Max(category.CurrentSequence, startSequence - 1);
        var baselineMaterialCode = minimumCurrentSequence == 0
            ? null
            : $"{category.NumberPrefix}{minimumCurrentSequence.ToString($"D{category.SequenceLength}")}";
        var candidate = await materials.ReserveNextMaterialCodeAsync(category, minimumCurrentSequence, cancellationToken);
        return new MaterialCodeReservation(candidate, baselineMaterialCode, false);
    }

    private async Task<U9LatestSequenceQueryResult> QueryLatestU9SequenceAsync(
        U9MaterialIntegrationConfiguration configuration,
        string token,
        MaterialCategory category,
        CancellationToken cancellationToken)
    {
        var latestSequence = category.CurrentSequence;
        var seenCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? codeCursor = category.CurrentSequence > 0
            ? $"{category.NumberPrefix}{category.CurrentSequence.ToString($"D{category.SequenceLength}")}"
            : null;
        for (var pageIndex = 0; pageIndex < MaximumU9MaterialReferencePages; pageIndex++)
        {
            // 固定查询首批数据，以料号游标推进；只需查找已知流水之后的号码。
            var payload = U9MaterialPayloadFactory.ReferencePayload(
                configuration.OrganizationCode, category.Code, U9MaterialReferencePageSize, afterCode: codeCursor);
            var page = await u9Client.QueryCustomerReferencesAsync(
                configuration.BaseUrl,
                configuration.CustomerQueryPath,
                token,
                payload,
                cancellationToken);
            if (page.ResponseCode == ExpiredU9TokenResponseCode)
            {
                token = (await AuthenticateU9Async(configuration, cancellationToken)).Token;
                page = await u9Client.QueryCustomerReferencesAsync(
                    configuration.BaseUrl,
                    configuration.CustomerQueryPath,
                    token,
                    payload,
                    cancellationToken);
            }
            if (page.ResponseCode != 0)
                throw new PdmRuleException($"U9C最新料号查询失败（ResCode={page.ResponseCode}）：{page.ResponseMessage ?? "未返回错误说明"}。");

            var countBeforePage = seenCodes.Count;
            foreach (var item in page.Customers)
            {
                var code = item.Code.Trim();
                if (codeCursor is not null && string.Compare(code, codeCursor, StringComparison.OrdinalIgnoreCase) <= 0)
                    throw new PdmRuleException("U9C最新料号查询未遵守料号游标条件，无法可靠确定当前最新序号。");
                if (!seenCodes.Add(code)) continue;
                if (TryParseMaterialSequence(code, category, out var sequence)) latestSequence = Math.Max(latestSequence, sequence);
            }

            if (page.RawCount > 0 && seenCodes.Count == countBeforePage)
                throw new PdmRuleException("U9C最新料号分页查询未向后推进，无法可靠确定当前最新序号。");
            if (seenCodes.Count > countBeforePage)
                codeCursor = seenCodes.Max(StringComparer.OrdinalIgnoreCase);
            if (page.RawCount == 0 || page.RawCount < U9MaterialReferencePageSize)
                return new(latestSequence, token);
        }

        throw new PdmRuleException($"U9C分类 {category.Code} 的料号超过可安全读取的分页范围，无法可靠确定当前最新序号。");
    }

    private static bool TryParseMaterialSequence(string materialCode, MaterialCategory category, out long sequence)
    {
        sequence = 0;
        if (!materialCode.StartsWith(category.NumberPrefix, StringComparison.OrdinalIgnoreCase)
            || materialCode.Length != category.NumberPrefix.Length + category.SequenceLength) return false;
        var suffix = materialCode[category.NumberPrefix.Length..];
        return suffix.All(char.IsDigit) && long.TryParse(suffix, out sequence);
    }

    private sealed record MaterialCodeReservation(
        string Code,
        string? BaselineMaterialCode,
        bool CalibratedFromU9);

    private sealed record U9LatestSequenceQueryResult(long Sequence, string Token);

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> ApproveAsync(Guid materialId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        return await ApproveCoreAsync(materialId, expectedRowVersion, actor, cancellationToken, standardizationApproval: true);
    }

    public async Task<PdmMaterial> RejectAsync(Guid materialId, long expectedRowVersion, string? comment, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var normalizedComment = comment?.Trim();
        if (string.IsNullOrWhiteSpace(normalizedComment)) throw new PdmRuleException("退回料品申请时必须填写原因。");
        if (normalizedComment.Length > 1000) throw new PdmRuleException("退回原因不能超过1000个字符。");
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing.IsArchived) throw new PdmRuleException("料品申请已经退回。");
        if (existing.ApprovalStatus != MaterialApprovalStatus.Draft) throw new PdmRuleException("只有待审批料品申请可以退回。");
        var rejectedAt = timeProvider.GetUtcNow();
        var rejected = await materials.ArchiveMaterialAsync(materialId, expectedRowVersion, actor, rejectedAt, cancellationToken);
        await repository.CreateUserNotificationsAsync([new UserNotification(
            Guid.NewGuid(), existing.CreatedBy, "MaterialMasterRejected", "料品申请已退回",
            $"{existing.MaterialCode} · {existing.Name} 被 {actor} 退回：{normalizedComment}",
            null, null, $"material-master:{existing.Id:N}:rejected:v{rejected.RowVersion}", rejectedAt, null)], cancellationToken);
        await AuditAsync(actor, "material.reject", rejected.Id, $"退回料品申请：{rejected.MaterialCode} · {rejected.Name}；原因：{normalizedComment}", cancellationToken);
        return rejected;
    }

    private async Task<string> CreateMaterialPayloadAsync(PdmMaterial material, MaterialCategoryRule rule,
        string organizationCode, string correlationId, string u9UnitCode, CancellationToken cancellationToken,
        ProjectBomHeaderKind? headerKind = null)
    {
        if (headerKind is null && material.Kind == MaterialKind.Product)
            headerKind = await U9MaterialCreationRules.FindHeaderKindAsync(materials, material.Id, cancellationToken);
        return U9MaterialPayloadFactory.CreatePayload(material, rule, organizationCode, correlationId, u9UnitCode, headerKind);
    }

    private async Task<(PdmMaterial Material, MaterialSyncTask Task)> ApproveCoreAsync(
        Guid materialId,
        long expectedRowVersion,
        string actor,
        CancellationToken cancellationToken,
        bool reserveCodeAtApproval = false,
        bool automaticApproval = false,
        Guid? releasePackageId = null,
        BomItem? approvedCopy = null,
        ProjectBomHeaderKind? headerKind = null,
        Guid? materialCodeApplicationId = null, bool standardizationApproval = false)
    {
        var material = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("物料主档不存在。");
        if (material.IsArchived) throw new PdmRuleException("已归档料品不能批准。");
        if (material.ApprovalStatus != MaterialApprovalStatus.Draft) throw new PdmRuleException("物料主档已经批准。");
        var category = await RequireCreatableCategoryAsync(material.CategoryCode, material.Kind, cancellationToken);
        if (historyProtection is not null) await historyProtection.CheckMaterialAsync(material, cancellationToken);
        var materialForApproval = material;
        if (reserveCodeAtApproval)
        {
            var reservation = await ReserveAvailableMaterialCodeAsync(category, material.UnitCode, cancellationToken);
            materialForApproval = material with { MaterialCode = reservation.Code };
        }
        string? confirmedBrand = null;
        if (brandCatalog is not null && headerKind is null && (standardizationApproval || automaticApproval))
        {
            var selection = await brandCatalog.ResolveAsync(materialForApproval.Brand, null, standardizationApproval, cancellationToken);
            materialForApproval = materialForApproval with { Brand = selection.Name };
            if (standardizationApproval) confirmedBrand = selection.Name;
        }
        // 旧申请可能没有规格，保留原校验和快照，不在重试时改写旧料品。
        if (headerKind is { } kind && !string.IsNullOrWhiteSpace(materialForApproval.Specification))
            await CheckBomHeaderDuplicateAsync(materialForApproval, kind, cancellationToken);
        else
        {
            var duplicateRule = await GetEffectiveDuplicateRuleAsync(category, cancellationToken);
            ValidateDuplicateRuleValues(duplicateRule, materialForApproval.Name, materialForApproval.Specification, materialForApproval.Brand);
            if (approvedCopy is not null && releasePackageId.HasValue && IsMaterialCopy(approvedCopy))
                RequireCopyMaterial(approvedCopy, materialForApproval);
            else
            {
                if (material.SourceBomItemId is Guid source && material.Id == CopyMaterialId(source))
                    throw new PdmRuleException("非标件副本必须通过对应的发布包终审批准。");
                var duplicates = await FindDuplicateMaterialsAsync(materialForApproval.Name, materialForApproval.Specification, materialForApproval.Brand, duplicateRule, materialId, cancellationToken);
                if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);
            }
        }
        ValidateForApproval(materialForApproval);
        var rule = new MaterialCategoryRule(material.Kind, category.Code, category.Name, category.DefaultSupplyMode, category.AllowCreate, category.UpdatedBy, category.UpdatedAt);
        ValidateSupplyMode(materialForApproval, rule);

        var now = timeProvider.GetUtcNow();
        var taskId = Guid.NewGuid();
        var correlationId = $"pdm-material-{material.Id:N}-v{expectedRowVersion}";
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var u9UnitCode = U9MaterialPayloadFactory.ResolveUnitCode(material.UnitCode);
        var payloadJson = await CreateMaterialPayloadAsync(materialForApproval, rule, configuration.OrganizationCode, correlationId, u9UnitCode, cancellationToken, headerKind);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        var task = new MaterialSyncTask(
            taskId,
            material.Id,
            MaterialSyncOperation.Create,
            MaterialSyncStatus.PreviewReady,
            correlationId,
            payloadJson,
            hash,
            0,
            null,
            null,
            null,
            null,
            null,
            now,
            now)
        {
            MaterialCodeApplicationId = materialCodeApplicationId,
            MaterialCode = materialForApproval.MaterialCode,
            MaterialKind = materialForApproval.Kind,
            MaterialName = materialForApproval.Name,
            Specification = materialForApproval.Specification,
            Brand = materialForApproval.Brand,
            Remark = materialForApproval.Remark,
            CategoryCode = materialForApproval.CategoryCode,
            RequestedBy = materialForApproval.CreatedBy,
            RequestedAt = materialForApproval.CreatedAt
        };
        var audit = new AuditEntry(
            Guid.NewGuid(),
            now,
            actor,
            releasePackageId.HasValue ? "material.release.approve" : automaticApproval ? "material.auto-approve" : "material.approve",
            nameof(PdmMaterial),
            material.Id.ToString(),
            releasePackageId?.ToString() ?? (automaticApproval
                ? $"按系统自动审批规则批准并生成U9C请求预览：{materialForApproval.MaterialCode} · {rule.U9CategoryCode}"
                : $"批准物料并生成U9C请求预览：{materialForApproval.MaterialCode} · {rule.U9CategoryCode}"));
        return await materials.ApproveAndEnqueueAsync(materialForApproval, expectedRowVersion, rule.U9CategoryCode, task, audit, cancellationToken, confirmedBrand);
    }

    private async Task<bool> RequiresApprovalAsync(string categoryCode, CancellationToken cancellationToken)
    {
        var configured = (await materials.GetMaterialApprovalRulesAsync(cancellationToken))
            .FirstOrDefault(rule => string.Equals(rule.CategoryCode, categoryCode, StringComparison.OrdinalIgnoreCase));
        return configured?.RequiresApproval ?? DefaultApprovalRule(categoryCode).RequiresApproval;
    }

    private static MaterialApprovalRule DefaultApprovalRule(string categoryCode) =>
        new(categoryCode, !string.Equals(categoryCode, "0204", StringComparison.OrdinalIgnoreCase));

    public async Task<PdmMaterial> ClassifyU9MaterialAsync(Guid materialId, MaterialKind kind, long expectedRowVersion,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        if (!Enum.IsDefined(kind) || kind == MaterialKind.Unclassified) throw new PdmRuleException("请选择 PLM 业务分类。");
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing is not { Kind: MaterialKind.Unclassified, SourceSystem: MaterialDataSource.U9C,
            ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false })
            throw new PdmRuleException("只有启用且未归类的 U9C 料品可以归类。");
        var updated = existing with { Kind = kind, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() };
        var saved = await materials.ClassifyU9MaterialAsync(updated, expectedRowVersion, cancellationToken);
        await AuditAsync(actor, "material.u9.classify", materialId, $"已为 U9C 料品 {saved.MaterialCode} 设置 PLM 业务分类。", cancellationToken);
        return saved;
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask? Task)> ChangeApprovedAsync(
        Guid materialId,
        SaveMaterialCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing.IsArchived) throw new PdmRuleException("已归档料品不能变更。");
        if (existing.ApprovalStatus != MaterialApprovalStatus.Approved)
            throw new PdmRuleException("只有已批准料品才能通过变更流程修改。");
        if (command.ExpectedRowVersion is null) throw new PdmRuleException("变更料品必须提供数据版本。");
        if (brandCatalog is not null) command = command with { Brand = await brandCatalog.NormalizeAsync(command.Brand, existing.Brand, cancellationToken) };
        var categoryCode = command.CategoryCode ?? existing.CategoryCode ?? existing.U9CategoryCode;
        if (string.IsNullOrWhiteSpace(categoryCode)) categoryCode = (await RequireEnabledCategoryRuleAsync(command.Kind, cancellationToken)).U9CategoryCode;
        var currentCategory = await materials.FindCategoryAsync(categoryCode, cancellationToken)
            ?? throw new PdmRuleException("料品分类不存在或尚未从U9C同步。");
        var updated = Normalize(materialId, command, existing, actor, timeProvider.GetUtcNow(), currentCategory.Code) with { MasterOwner = MaterialMasterOwner.Pdm };
        var duplicateRule = await GetEffectiveDuplicateRuleAsync(currentCategory, cancellationToken);
        ValidateDuplicateRuleValues(duplicateRule, updated.Name, updated.Specification, updated.Brand);
        var duplicates = await FindDuplicateMaterialsAsync(updated.Name, updated.Specification, updated.Brand, duplicateRule, materialId, cancellationToken);
        if (duplicates.Count > 0) throw DuplicateConflict(duplicateRule, duplicates);

        var u9FieldsChanged = HasU9MasterChanges(existing, updated);
        if (!u9FieldsChanged)
        {
            var saved = await materials.UpdatePlmMetadataAsync(updated, command.ExpectedRowVersion.Value, cancellationToken);
            await AuditAsync(actor, "material.plm-metadata.update", materialId,
                $"更新PLM专属字段，不生成U9C任务：{existing.MaterialCode}", cancellationToken);
            return (saved, null);
        }
        if (existing.SyncStatus == MaterialSyncStatus.Pending)
            throw new PdmRuleException("U9C同步请求正在执行，结果确认前不能再次修改U9字段。");

        var category = await RequireCreatableCategoryAsync(currentCategory.Code, command.Kind, cancellationToken);
        updated = Normalize(materialId, command, existing, actor, timeProvider.GetUtcNow(), category.Code) with { MasterOwner = MaterialMasterOwner.Pdm };
        ValidateForApproval(updated);
        var rule = new MaterialCategoryRule(updated.Kind, category.Code, category.Name, category.DefaultSupplyMode, category.AllowCreate, category.UpdatedBy, category.UpdatedAt);
        ValidateSupplyMode(updated, rule);

        var now = timeProvider.GetUtcNow();
        var operation = existing.U9SyncConfirmed ? MaterialSyncOperation.Update : MaterialSyncOperation.Create;
        var correlationId = existing.U9SyncConfirmed
            ? $"pdm-material-{materialId:N}-update-v{command.ExpectedRowVersion.Value}"
            : $"pdm-material-{materialId:N}-v{command.ExpectedRowVersion.Value}";
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var u9UnitCode = U9MaterialPayloadFactory.ResolveUnitCode(updated.UnitCode);
        var payloadJson = operation == MaterialSyncOperation.Update
            ? U9MaterialPayloadFactory.ModifyPayload(updated, correlationId, u9UnitCode, existing)
            : await CreateMaterialPayloadAsync(updated, rule, configuration.OrganizationCode, correlationId, u9UnitCode, cancellationToken);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        var requiresReadback = existing.SyncStatus == MaterialSyncStatus.NeedsReview && !existing.U9SyncConfirmed;
        var task = new MaterialSyncTask(Guid.NewGuid(), materialId, operation, requiresReadback ? MaterialSyncStatus.NeedsReview : MaterialSyncStatus.PreviewReady,
            correlationId, payloadJson, hash, 0, null, null, null, existing.U9ItemId, existing.U9ItemCode, now, now);
        var audit = new AuditEntry(Guid.NewGuid(), now, actor, "material.change", nameof(PdmMaterial), materialId.ToString(),
            existing.U9SyncConfirmed
                ? $"变更已同步料品并生成U9C修改预览：{existing.MaterialCode}"
                : $"变更未同步料品，废止旧请求并生成新的U9C创建预览：{existing.MaterialCode}");
        return await materials.UpdateAndEnqueueAsync(updated, command.ExpectedRowVersion.Value, task, audit, cancellationToken);
    }

    private static bool HasU9MasterChanges(PdmMaterial existing, PdmMaterial updated) =>
        !SameText(existing.Name, updated.Name)
        || !SameCode(existing.CategoryCode ?? existing.U9CategoryCode, updated.CategoryCode ?? updated.U9CategoryCode)
        || !SameCode(existing.UnitCode, updated.UnitCode)
        || !SameText(existing.Specification, updated.Specification)
        || !SameText(existing.Remark, updated.Remark)
        || !SameText(existing.Brand, updated.Brand)
        || !SameText(existing.Material, updated.Material)
        || !SameText(existing.SurfaceTreatment, updated.SurfaceTreatment)
        || !SameText(existing.PurchaseLink, updated.PurchaseLink)
        || NormalizeWeight(existing.Weight) != NormalizeWeight(updated.Weight);

    private static bool SameText(string? left, string? right) =>
        string.Equals(NormalizeComparisonText(left), NormalizeComparisonText(right), StringComparison.Ordinal);

    private static bool SameCode(string? left, string? right) =>
        string.Equals(NormalizeComparisonText(left), NormalizeComparisonText(right), StringComparison.OrdinalIgnoreCase);

    private static string? NormalizeComparisonText(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static decimal? NormalizeWeight(decimal? value) => value is null or 0m
        ? null
        : decimal.Round(value.Value, 6, MidpointRounding.AwayFromZero);

    public async Task<MaterialRemovalResult> RemoveAsync(Guid materialId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing.RowVersion != expectedRowVersion)
            throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
        if (existing.SourceSystem != MaterialDataSource.Pdm || existing.MasterOwner != MaterialMasterOwner.Pdm)
            throw new PdmRuleException("仅PLM建档来源的料品可申请物理删除；U9C历史来源料品请使用停用，以保留原系统关联。");
        if (await materials.HasMaterialReferencesAsync(materialId, cancellationToken))
            throw new PdmRuleException("料品已被BOM引用或来源于BOM，不能删除；可改为停用。");
        if ((await materials.ListSyncTasksAsync(cancellationToken)).Any(task =>
                task.MaterialId == materialId && task.Status == MaterialSyncStatus.Pending))
            throw new PdmRuleException("U9C同步请求正在执行，结果确认前不能删除。");

        var deletedFromU9 = await EnsureMaterialAbsentFromU9Async(existing, actor, role, cancellationToken);
        var deleted = await materials.DeleteLocalMaterialAsync(materialId, expectedRowVersion, true, cancellationToken);
        await AuditAsync(actor, deletedFromU9 ? "material.delete-synchronized" : "material.delete-local", deleted.Id,
            deletedFromU9
                ? $"同步删除料品：{deleted.MaterialCode}；U9C删除成功并回查确认不存在后删除PLM主档；删除前已确认无PLM/BOM引用。"
                : $"安全删除料品：{deleted.MaterialCode}；删除前已确认无BOM引用且U9C实时查询不存在；本地历史同步标记={existing.U9SyncConfirmed}；清理本地同步任务，未调用U9C写接口。", cancellationToken);
        return new MaterialRemovalResult(deleted, true, false);
    }

    public async Task<MaterialRemovalReadiness> InspectRemovalAsync(
        Guid materialId,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var material = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmNotFoundException("物料主档不存在。");
        var referenceCount = await materials.CountMaterialReferencesAsync(materialId, cancellationToken);
        var isPdmMaster = material.SourceSystem == MaterialDataSource.Pdm && material.MasterOwner == MaterialMasterOwner.Pdm;
        var localPreconditionsPassed = isPdmMaster && referenceCount == 0;
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var synchronizedDeleteAvailable = localPreconditionsPassed
            && configuration.WriteEnabled
            && !string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext)
            && string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase)
            && string.Equals(configuration.ItemDeletePath, U9MaterialContract.DeletePath, StringComparison.OrdinalIgnoreCase);
        var decision = !isPdmMaster
            ? "U9C历史来源或尚未接管的料品保留原系统关联，不从PLM发起物理删除，请使用停用。"
            : referenceCount > 0
                ? $"PLM中已有{referenceCount}处BOM引用，不能删除。"
                : synchronizedDeleteAvailable
                    ? "PLM未发现引用；若U9C存在，将先由U9C删除接口校验引用并删除，回查确认不存在后才删除PLM主档。"
                    : "PLM未发现引用；U9C真实写入或删除接口尚未启用，只能删除U9C中不存在的料品。";
        return new MaterialRemovalReadiness(
            material.Id,
            material.MaterialCode,
            referenceCount,
            isPdmMaster,
            localPreconditionsPassed,
            U9ReferenceCheckAvailable: false,
            SynchronizedDeleteAvailable: synchronizedDeleteAvailable,
            decision);
    }

    public async Task<PdmMaterial> ArchiveAsync(Guid materialId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken) =>
        (await SetAvailabilityAsync(materialId, expectedRowVersion, false, actor, role, cancellationToken)).Material;

    public async Task<PdmMaterial> ReactivateAsync(Guid materialId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken) =>
        (await SetAvailabilityAsync(materialId, expectedRowVersion, true, actor, role, cancellationToken)).Material;

    public async Task<(PdmMaterial Material, MaterialSyncTask? Task)> SetAvailabilityAsync(
        Guid materialId, long expectedRowVersion, bool enabled, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken)
            ?? throw new PdmNotFoundException("物料主档不存在。");
        if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("料品已被其他用户修改，请刷新后重试。");
        if (existing.IsArchived == !enabled) throw new PdmRuleException(enabled ? "料品当前已启用。" : "料品当前已停用。");
        if (existing.SyncStatus == MaterialSyncStatus.Pending) throw new PdmRuleException("料品正在同步U9C，请等待结果后再修改启停状态。");
        var at = timeProvider.GetUtcNow();
        var linked = existing.U9SyncConfirmed || existing.SourceSystem == MaterialDataSource.U9C || existing.MasterOwner == MaterialMasterOwner.U9C;
        if (!linked)
        {
            var local = enabled
                ? await materials.ReactivateMaterialAsync(materialId, expectedRowVersion, actor, at, cancellationToken)
                : await materials.ArchiveMaterialAsync(materialId, expectedRowVersion, actor, at, cancellationToken);
            await AuditAsync(actor, enabled ? "material.reactivate" : "material.archive", materialId,
                $"PLM料品{(enabled ? "启用" : "停用")}：{existing.MaterialCode}；尚未对接U9C，保留原料号及历史。", cancellationToken);
            return (local, null);
        }
        var updated = existing with
        {
            IsArchived = !enabled, ArchivedBy = enabled ? null : actor, ArchivedAt = enabled ? null : at,
            MasterOwner = MaterialMasterOwner.Pdm, UpdatedBy = actor, UpdatedAt = at
        };
        var correlation = $"pdm-availability-{materialId:N}-v{expectedRowVersion}";
        var payload = U9MaterialPayloadFactory.AvailabilityPayload(existing.MaterialCode, enabled, correlation);
        var task = new MaterialSyncTask(Guid.NewGuid(), materialId, MaterialSyncOperation.SetAvailability, MaterialSyncStatus.PreviewReady,
            correlation, payload, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), 0, at, null, null,
            existing.U9ItemId, existing.U9ItemCode, at, at);
        var audit = new AuditEntry(Guid.NewGuid(), at, actor, enabled ? "material.reactivate" : "material.archive",
            nameof(PdmMaterial), materialId.ToString(), $"PLM料品{(enabled ? "启用" : "停用")}并自动同步U9C：{existing.MaterialCode}；仅同步启停，回查确认后标记成功，失败保留PLM决定并允许重试。");
        return await materials.UpdateAndEnqueueAsync(updated, expectedRowVersion, task, audit, cancellationToken);
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask? Task)> ReconcileMasterAsync(
        Guid materialId, long expectedRowVersion, U9ItemReference actual, bool synchronize,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existing = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("料品主档不存在。");
        if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("料品已被修改，请刷新后重新对账。");
        if (!SameCode(actual.U9ItemCode, existing.MaterialCode)) throw new PdmRuleException("U9C返回料号与当前料品不一致，未改动PLM。");
        if (!string.IsNullOrWhiteSpace(existing.U9ItemId) && !string.IsNullOrWhiteSpace(actual.U9ItemId) && existing.U9ItemId != actual.U9ItemId)
            throw new PdmRuleException("U9C内部标识与原映射不一致，已保留PLM原料号和关联，请先核对。");
        var at = timeProvider.GetUtcNow();
        var incoming = MaterialMasterReconciliation.Snapshot(existing, actual, at);
        var reconciled = MaterialMasterReconciliation.Merge(existing, incoming);
        if (!synchronize || reconciled.U9ReconciliationMessage is null)
            return (await materials.UpsertU9MaterialAsync(incoming, cancellationToken), null);
        if (existing.ApprovalStatus != MaterialApprovalStatus.Approved)
            throw new PdmRuleException("草稿不能同步覆盖U9C，请先完成料品审批。");
        if (!existing.U9SyncConfirmed && existing.SourceSystem != MaterialDataSource.U9C)
            throw new PdmRuleException("同号料品尚未确认U9C映射，请先核对建档任务，不能直接覆盖。");
        if (U9MaterialContract.EffectiveState(actual) is null)
            throw new PdmRuleException("U9C未返回启停状态，已保留PLM资料，请核对接口后重试。");
        var correlation = $"pdm-reconcile-{materialId:N}-v{expectedRowVersion}";
        var payload = U9MaterialPayloadFactory.ModifyPayload(existing, correlation, U9MaterialPayloadFactory.ResolveUnitCode(existing.UnitCode),
            incoming, synchronizeAvailability: true);
        var task = new MaterialSyncTask(Guid.NewGuid(), materialId, MaterialSyncOperation.Update, MaterialSyncStatus.PreviewReady,
            correlation, payload, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), 0, at, null, null,
            existing.U9ItemId, existing.U9ItemCode, at, at);
        var updated = reconciled with { UpdatedBy = actor, UpdatedAt = at };
        return await materials.UpdateAndEnqueueAsync(updated, expectedRowVersion, task,
            new AuditEntry(Guid.NewGuid(), at, actor, "material.reconcile.sync", nameof(PdmMaterial), materialId.ToString(),
                $"按PLM已批准基线同步U9C：{existing.MaterialCode}；差异：{reconciled.U9ReconciliationMessage}"), cancellationToken);
    }

    private async Task<bool> EnsureMaterialAbsentFromU9Async(
        PdmMaterial material, string actor, UserRole role, CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var lookup = await LookupRemovalAsync(material, configuration, false, cancellationToken);
        if (lookup.Item is null) return false;
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        return await DeleteAndVerifyRemovalAsync(material, lookup, null, cancellationToken);
    }

    internal bool U9WritesPaused => u9Client.WritesPaused;

    internal sealed record RemovalLookup(U9MaterialIntegrationConfiguration Configuration,
        U9AuthenticationResult Authentication, U9ItemReference? Item, IReadOnlyList<string> References);

    internal async Task<RemovalLookup> LookupRemovalAsync(PdmMaterial material,
        U9MaterialIntegrationConfiguration configuration, bool header, CancellationToken cancellationToken)
    {
        if (!string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Query路径与已冻结的官方合同不一致，无法安全删除。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("U9C应用密钥尚未配置，无法确认料品不存在，已阻止删除。");

        var authentication = await u9Client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);
        var result = await u9Client.QueryItemsAsync(
            configuration.BaseUrl,
            configuration.ItemQueryPath,
            authentication.Token,
            U9MaterialPayloadFactory.QueryPayload(material.MaterialCode, $"pdm-delete-check-{Guid.NewGuid():N}"),
            cancellationToken);
        if (result.ResponseCode != 0)
            throw new PdmRuleException($"U9C删除前查询失败（ResCode={result.ResponseCode}）：{result.ResponseMessage ?? "未返回错误说明"}；已阻止删除。");
        var existingItem = result.Items.FirstOrDefault(item => SameCode(item.U9ItemCode, material.MaterialCode));
        if (!header) return new(configuration, authentication, existingItem, []);
        if (result.Items.Count > 1 || existingItem is null && result.Items.Count != 0)
            throw new PdmRuleException("U9C 料号查询结果不唯一或编码不符，请核对组织、料号和料品档案。");
        if (existingItem is not null && (!material.U9SyncConfirmed || !SameCode(material.U9ItemCode, material.MaterialCode)
            || !long.TryParse(existingItem.U9ItemId, out var id) || id <= 0 || existingItem.U9ItemId != material.U9ItemId
            || existingItem.U9CategoryCode is { Length: > 0 } category && !SameCode(category, material.CategoryCode)))
            throw new PdmRuleException("U9C 料号、内部标识或分类与 PLM 的原始映射不一致，请先对账。");
        var references = await u9Client.QueryBomHeaderReferencesAsync(configuration.BaseUrl, authentication.Token,
            configuration.OrganizationCode, material.MaterialCode, existingItem?.U9ItemId, cancellationToken, mappedItemId: material.U9ItemId);
        return new(configuration, authentication, existingItem, references.References);
    }

    internal async Task<bool> DeleteAndVerifyRemovalAsync(PdmMaterial material,
        RemovalLookup lookup, Action<bool>? setUnconfirmed, CancellationToken cancellationToken)
    {
        if (lookup.Item is not { } existingItem) return false;
        if (U9WritesPaused) throw new PdmRuleException(U9RuntimePolicy.PausedMessage);
        var header = setUnconfirmed is not null;
        var configuration = lookup.Configuration;
        var authentication = lookup.Authentication;
        if (!configuration.WriteEnabled)
            throw new PdmRuleException($"U9C已存在料品 {material.MaterialCode}，但U9C真实写入尚未启用；未删除U9C和PLM主档。");
        if (!string.Equals(configuration.ItemDeletePath, U9MaterialContract.DeletePath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Delete路径与已冻结的官方合同不一致；未删除U9C和PLM主档。");

        if (header && (!SameCode(existingItem.U9ItemCode, material.MaterialCode) ||
            string.IsNullOrWhiteSpace(existingItem.U9ItemId) || existingItem.U9ItemId != material.U9ItemId))
            throw new PdmConflictException("U9C 料品身份发生变化，请重新核对。");
        var correlationId = $"pdm-delete-{Guid.NewGuid():N}";
        U9BusinessBatchResult deletion;
        cancellationToken.ThrowIfCancellationRequested();
        setUnconfirmed?.Invoke(true);
        try
        {
            deletion = await u9Client.PostBatchAsync(
                configuration.BaseUrl,
                configuration.ItemDeletePath,
                authentication.Token,
                U9MaterialPayloadFactory.DeletePayload(material, existingItem, correlationId),
                cancellationToken);
        }
        catch (PdmRuleException exception)
        {
            throw new PdmRuleException($"U9C删除请求未确认：{exception.Message}；PLM主档保持不变，请先回查U9C后重试。");
        }

        if (header && (deletion.ResponseCode != 0 || deletion.Rows.Any(row => !row.IsSuccess)))
        {
            setUnconfirmed!(false);
            throw new PdmRuleException("U9C 拒绝删除该料品，请核对库存、采购、生产和其他业务引用。已保留 PLM 料品及绑定。");
        }
        if (deletion.ResponseCode != 0)
            throw new PdmRuleException($"U9C拒绝删除料品 {material.MaterialCode}（ResCode={deletion.ResponseCode}）：{deletion.ResponseMessage ?? "未返回错误说明"}；PLM主档保持不变。");
        var failedRow = deletion.Rows.FirstOrDefault(row => !row.IsSuccess);
        if (failedRow is not null)
            throw new PdmRuleException($"U9C拒绝删除料品 {material.MaterialCode}：{failedRow.ErrorMessage ?? "可能存在业务引用"}；PLM主档保持不变。");

        var verification = await u9Client.QueryItemsAsync(
            configuration.BaseUrl,
            configuration.ItemQueryPath,
            authentication.Token,
            U9MaterialPayloadFactory.QueryPayload(material.MaterialCode, $"{correlationId}-verify"),
            cancellationToken);
        if (verification.ResponseCode != 0)
            throw new PdmRuleException($"U9C删除后回查失败（ResCode={verification.ResponseCode}）：{verification.ResponseMessage ?? "未返回错误说明"}；PLM主档保持不变，请人工确认U9C结果。");
        if (verification.Items.Any(item => string.Equals(item.U9ItemCode?.Trim(), material.MaterialCode, StringComparison.OrdinalIgnoreCase)))
            throw new PdmRuleException($"U9C返回删除成功，但回查仍存在料品 {material.MaterialCode}；PLM主档保持不变。");
        if (header)
        {
            if (verification.Items.Count != 0)
                throw new PdmRuleException("U9C 回查返回了其他料号，无法确认删除结果。");
            await u9Client.QueryBomHeaderReferencesAsync(configuration.BaseUrl, authentication.Token,
                configuration.OrganizationCode, material.MaterialCode, null, cancellationToken, mappedItemId: material.U9ItemId);
        }
        return true;
    }

    private static void RequireUsableBomMaterial(PdmMaterial material)
    {
        if (MaterialMasterReconciliation.UsageBlocker(material) is string blocker) throw new PdmRuleException(blocker);
        if (material.Kind == MaterialKind.Unclassified) throw new PdmRuleException("请先设置该料品的 PLM 业务分类，再引用到 BOM。");
        if (material.IsArchived) throw new PdmRuleException("已归档料品不能建立新的BOM引用。");
        if (material.U9IsEffective == false) throw new PdmRuleException("U9C已停用的料品不能建立新的BOM引用。");
        if (material.ApprovalStatus != MaterialApprovalStatus.Approved) throw new PdmRuleException("BOM只能引用已批准的料品主档。");
    }

    // A reference saved by the picker must still point to the code just saved on the BOM.
    // Older direct links can start from an unnumbered row.
    private static void RequireCurrentBomLinkTarget(BomItem item, string? code, bool requireMatchingCode)
    {
        if (item.IsManuallyExcluded || item.IsPendingRemoval
            || ((requireMatchingCode || !string.IsNullOrWhiteSpace(item.DrawingNumber))
                && !string.Equals(item.DrawingNumber?.Trim() ?? "", code?.Trim() ?? "", StringComparison.OrdinalIgnoreCase)))
            throw new PdmConflictException("BOM物料已变更或移除，未修改料品关联，请刷新后核对。");
    }

    public async Task<PdmMaterial> LinkBomMaterialsAsync(Guid projectId, IReadOnlyList<Guid> itemIds, Guid materialId, string actor, UserRole role, CancellationToken cancellationToken, bool requireMatchingCode = false)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        var material = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("料品主档不存在。");
        RequireUsableBomMaterial(material);
        var ids = itemIds.ToHashSet();
        if (ids.Count == 0) throw new PdmRuleException("请选择BOM物料。");
        var items = new List<BomItem>();
        foreach (var kind in new[] { BomKind.Standard, BomKind.NonStandard, BomKind.Electrical })
            items.AddRange((await repository.GetBomAsync(projectId, kind, cancellationToken)).Where(item => ids.Contains(item.Id) && !item.IsManuallyExcluded));
        if (items.Count != ids.Count) throw new PdmNotFoundException("所选BOM物料不存在或已删除。");
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(projectId, cancellationToken), items);
        foreach (var item in items) RequireManualMaterialLinkAllowed(item);
        foreach (var kind in items.Select(item => item.Kind).Distinct())
            await RequireBomKindEditAsync(projectId, kind, actor, role, cancellationToken);
        foreach (var item in items) RequireCurrentBomLinkTarget(item, material.MaterialCode, requireMatchingCode);
        foreach (var item in items.DistinctBy(item => (item.Kind, item.DrawingNumber, item.Specification, item.Brand)))
            EnsureStandardMaterialIdentity(item, material);
        await materials.LinkBomItemsAsync(ids.ToArray(), material.Id, actor, timeProvider.GetUtcNow(), cancellationToken, items);
        await AuditAsync(actor, "material.link-bom-batch", material.Id, $"BOM批量引用料品：{ids.Count} → {material.MaterialCode}", cancellationToken);
        return material;
    }

    public async Task<PdmMaterial> LinkBomMaterialAsync(LinkBomMaterialCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, command.ProjectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        var bomItem = await repository.FindBomItemAsync(command.ProjectId, command.BomItemId, cancellationToken)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(command.ProjectId, cancellationToken), [bomItem]);
        await RequireBomKindEditAsync(command.ProjectId, bomItem.Kind, actor, role, cancellationToken);
        var material = await materials.FindMaterialAsync(command.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("料品主档不存在。");
        RequireUsableBomMaterial(material);
        RequireCurrentBomLinkTarget(bomItem, material.MaterialCode, command.RequireMatchingCode);
        EnsureStandardMaterialIdentity(bomItem, material);
        await materials.LinkBomItemsAsync([command.BomItemId], material.Id, actor, timeProvider.GetUtcNow(), cancellationToken, [bomItem]);
        await AuditAsync(actor, "material.link-bom", material.Id, $"BOM引用料品：{command.BomItemId} → {material.MaterialCode}", cancellationToken);
        return material;
    }

    public async Task<PdmMaterial?> SetBomMaterialLinkByCodeAsync(Guid projectId, Guid bomItemId, string? materialCode, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        var bomItem = await repository.FindBomItemAsync(projectId, bomItemId, cancellationToken)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(projectId, cancellationToken), [bomItem]);
        if (string.IsNullOrWhiteSpace(materialCode))
        {
            RequireManualMaterialLinkAllowed(bomItem);
            RequireCurrentBomLinkTarget(bomItem, null, true);
            await materials.UnlinkBomItemAsync(bomItemId, cancellationToken, bomItem);
            await AuditAsync(actor, "material.unlink-bom", bomItemId, "型号或品牌已变更，解除原料品引用。", cancellationToken);
            return null;
        }
        var material = await materials.FindMaterialByCodeAsync(materialCode.Trim(), cancellationToken)
            ?? throw new PdmNotFoundException("自动匹配的料品主档不存在，请重新核对型号。");
        RequireUsableBomMaterial(material);
        EnsureStandardMaterialIdentity(bomItem, material);
        RequireCurrentBomLinkTarget(bomItem, material.MaterialCode, true);
        await materials.LinkBomItemsAsync([bomItemId], material.Id, actor, timeProvider.GetUtcNow(), cancellationToken, [bomItem]);
        await AuditAsync(actor, "material.link-bom", material.Id, $"型号自动关联：{bomItemId} → {material.MaterialCode}", cancellationToken);
        return material;
    }

    public async Task<PdmMaterial> LinkAutomaticallyMatchedBomMaterialAsync(LinkBomMaterialCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.BomEdit, cancellationToken);
        await ProjectPermissionPolicy.RequireAsync(repository, command.ProjectId, actor, role, PermissionCodes.BomEdit, cancellationToken);
        var bomItem = await repository.FindBomItemAsync(command.ProjectId, command.BomItemId, cancellationToken)
            ?? throw new PdmNotFoundException("BOM物料不存在。");
        BomReleaseLock.EnsureAvailable(await repository.ListActiveBomLocksAsync(command.ProjectId, cancellationToken), [bomItem]);
        await RequireBomKindEditAsync(command.ProjectId, bomItem.Kind, actor, role, cancellationToken);
        var material = await materials.FindMaterialAsync(command.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("料品主档不存在。");
        RequireUsableBomMaterial(material);
        EnsureStandardMaterialIdentity(bomItem, material, allowMissingDrawingIdentity: true);
        await materials.LinkBomItemAsync(command.BomItemId, material.Id, actor, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material.auto-link-bom", material.Id, $"唯一型号自动关联：{command.BomItemId} → {material.MaterialCode}", cancellationToken);
        return material;
    }

    private Task RequireBomKindEditAsync(Guid projectId, BomKind kind, string actor, UserRole role, CancellationToken cancellationToken) =>
        ProjectPermissionPolicy.RequireAsync(repository, projectId, actor, role, BomMaterialRowUpdatePermission(kind), cancellationToken);

    private static string BomMaterialRowUpdatePermission(BomKind kind) =>
        kind == BomKind.Electrical ? "bom.electrical.row.update" : "bom.mechanical.row.update";

    private static void EnsureStandardMaterialIdentity(BomItem item, PdmMaterial material, bool allowMissingDrawingIdentity = false)
    {
        RequireManualMaterialLinkAllowed(item);
        if (item.Kind != BomKind.Standard) return;
        var issues = allowMissingDrawingIdentity
            ? StandardBomMaterialMasterBlockingIssues(item, material)
            : StandardBomMaterialMasterIssues(item, material);
        if (issues.Count == 0) return;
        throw new PdmRuleException(
            $"料号 {material.MaterialCode} 与当前标准件的型号、品牌未形成唯一对应，已取消关联：{string.Join('、', issues)}。");
    }

    public async Task<MaterialSyncTask> RetrySyncTaskAsync(Guid taskId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.MaterialManage, cancellationToken);
        var existingTask = await materials.FindSyncTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        var material = await materials.FindMaterialAsync(existingTask.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的料品主档不存在。");
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var u9UnitCode = U9MaterialPayloadFactory.ResolveUnitCode(material.UnitCode);
        string payloadJson;
        if (existingTask.Operation == MaterialSyncOperation.Create)
        {
            var categoryCode = material.CategoryCode ?? material.U9CategoryCode
                ?? throw new PdmRuleException("料品缺少U9C分类，无法重新生成创建请求。");
            var category = await materials.FindCategoryAsync(categoryCode, cancellationToken)
                ?? throw new PdmRuleException($"料品分类 {categoryCode} 不存在，无法重新生成创建请求。");
            var rule = new MaterialCategoryRule(
                material.Kind,
                category.Code,
                category.Name,
                category.DefaultSupplyMode,
                category.AllowCreate,
                category.UpdatedBy,
                category.UpdatedAt);
            payloadJson = await CreateMaterialPayloadAsync(
                material,
                rule,
                configuration.OrganizationCode,
                existingTask.CorrelationId,
                u9UnitCode, cancellationToken);
        }
        else if (existingTask.Operation is MaterialSyncOperation.Update or MaterialSyncOperation.SetAvailability)
        {
            // 重试保留人工确认的属性范围，不能扩展为整个料品覆盖。
            payloadJson = existingTask.PayloadJson;
        }
        else
        {
            throw new PdmRuleException("当前同步任务类型不受支持。");
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson)));
        var task = await materials.RetrySyncTaskAsync(taskId, payloadJson, hash, timeProvider.GetUtcNow(), cancellationToken);
        await AuditAsync(actor, "material.sync.retry", task.MaterialId,
            $"按当前U9C单位编码重新生成同步任务：{task.CorrelationId}；单位：{u9UnitCode}", cancellationToken);
        return task;
    }

    public Task<MaterialSyncTask> ScheduleAutomaticSyncAsync(Guid taskId, CancellationToken cancellationToken) =>
        materials.ScheduleSyncTaskAsync(taskId, timeProvider.GetUtcNow(), cancellationToken);

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> RecoverConflictingMaterialCodeAsync(
        Guid taskId,
        string actor,
        CancellationToken cancellationToken,
        bool synchronizeWithU9 = false)
    {
        var previousTask = await materials.FindSyncTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        if (previousTask.Operation != MaterialSyncOperation.Create
            || previousTask.Status is not (MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
            throw new PdmRuleException("只有重复号导致的创建失败任务才能自动换号。");
        _ = synchronizeWithU9;
        return await ReassignUnsynchronizedMaterialCodeAsync(
            previousTask, actor, "U9C重复料号", "material.code.reassign-after-u9-conflict", cancellationToken);
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> EnsureMaterialCodeBaselineAsync(
        Guid taskId,
        string actor,
        CancellationToken cancellationToken)
    {
        var task = await materials.FindSyncTaskAsync(taskId, cancellationToken)
            ?? throw new PdmNotFoundException("U9C同步任务不存在。");
        var material = await materials.FindMaterialAsync(task.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的料品主档不存在。");
        if (task.Operation != MaterialSyncOperation.Create
            || task.Status is not (MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview)
            || material.U9SyncConfirmed)
            return (material, task);

        var category = await RequireCreatableCategoryAsync(material.CategoryCode, material.Kind, cancellationToken);
        var startSequence = await materials.GetMaterialCodeStartSequenceAsync(cancellationToken);
        if (TryParseMaterialSequence(material.MaterialCode, category, out var sequence) && sequence >= startSequence)
            return (material, task);

        return await ReassignUnsynchronizedMaterialCodeAsync(
            task, actor, $"原料号低于PLM起始流水 {startSequence}", "material.code.reassign-to-baseline", cancellationToken);
    }

    private async Task<(PdmMaterial Material, MaterialSyncTask Task)> ReassignUnsynchronizedMaterialCodeAsync(
        MaterialSyncTask previousTask,
        string actor,
        string reason,
        string auditAction,
        CancellationToken cancellationToken)
    {
        var material = await materials.FindMaterialAsync(previousTask.MaterialId, cancellationToken)
            ?? throw new PdmNotFoundException("同步任务对应的料品主档不存在。");
        if (material.U9SyncConfirmed)
            throw new PdmRuleException("料品已经完成U9C同步，不能自动换号。");
        var category = await RequireCreatableCategoryAsync(material.CategoryCode, material.Kind, cancellationToken);
        var configuration = await RequireU9ConfigurationAsync(cancellationToken);
        var startSequence = await materials.GetMaterialCodeStartSequenceAsync(cancellationToken);
        if (historyProtection is not null) await historyProtection.CheckMaterialAsync(material, cancellationToken, configuration);
        var replacementCode = await materials.ReserveNextMaterialCodeAsync(
            category, Math.Max(category.CurrentSequence, startSequence - 1), cancellationToken);
        var replacementMaterial = material with
        {
            MaterialCode = replacementCode,
            SyncStatus = MaterialSyncStatus.PreviewReady,
            UpdatedBy = actor,
            UpdatedAt = timeProvider.GetUtcNow(),
            RowVersion = material.RowVersion + 1
        };
        var rule = new MaterialCategoryRule(
            material.Kind, category.Code, category.Name, category.DefaultSupplyMode,
            category.AllowCreate, category.UpdatedBy, category.UpdatedAt);
        var correlationId = $"pdm-reissue-{Guid.NewGuid():N}";
        var u9UnitCode = U9MaterialPayloadFactory.ResolveUnitCode(material.UnitCode);
        var payloadJson = await CreateMaterialPayloadAsync(
            replacementMaterial, rule, configuration.OrganizationCode, correlationId, u9UnitCode, cancellationToken);
        var replacementTask = new MaterialSyncTask(
            Guid.NewGuid(), material.Id, MaterialSyncOperation.Create, MaterialSyncStatus.PreviewReady,
            correlationId, payloadJson, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payloadJson))),
            0, timeProvider.GetUtcNow(), null, null, null, null, timeProvider.GetUtcNow(), timeProvider.GetUtcNow())
        { MaterialCodeApplicationId = previousTask.MaterialCodeApplicationId };
        var audit = new AuditEntry(
            Guid.NewGuid(), timeProvider.GetUtcNow(), actor, auditAction,
            nameof(PdmMaterial), material.Id.ToString(),
            $"{reason}：{material.MaterialCode}；按PLM本地流水自动重新分配为 {replacementCode}，旧同步任务已废止。");
        return await materials.ReassignMaterialCodeAndEnqueueAsync(
            replacementMaterial, material.RowVersion, material.MaterialCode,
            previousTask, replacementTask, audit, cancellationToken);
    }

    private async Task<MaterialCategory> SynchronizeCategoryCounterFromU9Async(
        MaterialCategory category,
        string actor,
        CancellationToken cancellationToken)
    {
        var scopedCategories = (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(candidate => candidate.AllowCreate
                && candidate.IsActive
                && string.Equals(candidate.CounterScope, category.CounterScope, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (scopedCategories.Length == 0) scopedCategories = [category];

        var configuration = await RequireU9ConfigurationAsync(cancellationToken);
        var authentication = await AuthenticateU9Async(configuration, cancellationToken);
        var token = authentication.Token;
        var latestU9Sequence = 0L;
        foreach (var candidate in scopedCategories)
        {
            var query = await QueryLatestU9SequenceAsync(configuration, token, candidate, cancellationToken);
            token = query.Token;
            latestU9Sequence = Math.Max(latestU9Sequence, query.Sequence);
        }

        if (latestU9Sequence <= category.CurrentSequence) return category;
        var saved = await materials.AdvanceCategoryCounterAsync(category, latestU9Sequence, cancellationToken);
        await AuditAsync(actor, "material.category.counter-auto-calibrate", saved.Code,
            $"多级BOM表头料号自动分配前读取U9C同类最新流水并向前校准：{saved.NumberPrefix}{saved.CurrentSequence.ToString($"D{saved.SequenceLength}")}。",
            cancellationToken);
        return saved;
    }

    public async Task<int> SynchronizeActiveCategoryCountersFromU9Async(string actor, CancellationToken cancellationToken)
    {
        var categories = (await materials.ListCategoriesAsync(true, cancellationToken))
            .Where(category => category.AllowCreate && category.IsActive)
            .GroupBy(category => category.CounterScope, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        if (categories.Length == 0) return 0;
        var configuration = await RequireU9ConfigurationAsync(cancellationToken);
        var authentication = await AuthenticateU9Async(configuration, cancellationToken);
        var token = authentication.Token;
        var advanced = 0;
        foreach (var category in categories)
        {
            var query = await QueryLatestU9SequenceAsync(configuration, token, category, cancellationToken);
            token = query.Token;
            var latestU9Sequence = query.Sequence;
            if (latestU9Sequence <= category.CurrentSequence) continue;
            var saved = await materials.AdvanceCategoryCounterAsync(category, latestU9Sequence, cancellationToken);
            advanced++;
            await AuditAsync(actor, "material.category.counter-auto-calibrate", saved.Code,
                $"定时读取U9C分类最新料号后向前校准流水：{saved.NumberPrefix}{saved.CurrentSequence.ToString($"D{saved.SequenceLength}")}。",
                cancellationToken);
        }
        return advanced;
    }

    private async Task<U9MaterialIntegrationConfiguration> RequireU9ConfigurationAsync(CancellationToken cancellationToken)
    {
        var configuration = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        if (!string.Equals(configuration.ItemQueryPath, U9MaterialContract.QueryPath, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException("U9C料品Query路径与已冻结的官方合同不一致。");
        if (string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext))
            throw new PdmRuleException("U9C应用密钥尚未配置。");
        return configuration;
    }

    private Task<U9AuthenticationResult> AuthenticateU9Async(
        U9MaterialIntegrationConfiguration configuration,
        CancellationToken cancellationToken) =>
        u9Client.AuthenticateAsync(new(
            configuration.BaseUrl,
            configuration.EnterpriseCode,
            configuration.OrganizationCode,
            configuration.UserCode,
            configuration.ClientId,
            secretProtector.Unprotect(configuration.ClientSecretCiphertext)), cancellationToken);

    public async Task<MaterialCategoryRule> SaveCategoryRuleAsync(SaveMaterialCategoryRuleCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        if (command.PdmKind == MaterialKind.Unclassified) throw new PdmRuleException("未归类的料品不使用取号规则。");
        var code = command.U9CategoryCode.Trim();
        if (code.Length is < 2 or > 20 || code.Any(character => !char.IsLetterOrDigit(character)))
            throw new PdmRuleException("U9C料品分类编码只能包含2到20位字母或数字。");
        var name = Required(command.U9CategoryName, "U9C料品分类名称");
        var rule = new MaterialCategoryRule(command.PdmKind, code, name, command.DefaultSupplyMode, command.IsEnabled, actor, timeProvider.GetUtcNow());
        var saved = await materials.SaveCategoryRuleAsync(rule, cancellationToken);
        await AuditAsync(actor, "material.category-rule.update", saved.PdmKind.ToString(), $"更新U9C料品分类规则：{saved.PdmKind} → {saved.U9CategoryCode}", cancellationToken);
        return saved;
    }

    public async Task<MaterialCategory> SaveCategoryAsync(SaveMaterialCategoryCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        if (command.PdmKind == MaterialKind.Unclassified) throw new PdmRuleException("未归类的目录请将 PLM 业务分类留空。");
        var code = Required(command.Code, "分类编码");
        if (code.Length > 20 || code.Any(character => !char.IsLetterOrDigit(character)))
            throw new PdmRuleException("分类编码只能包含1到20位字母或数字。");
        var parentCode = Clean(command.ParentCode);
        if (string.Equals(code, parentCode, StringComparison.OrdinalIgnoreCase)) throw new PdmRuleException("分类不能将自己设置为上级分类。");
        if (parentCode is not null && await materials.FindCategoryAsync(parentCode, cancellationToken) is null)
            throw new PdmRuleException("上级料品分类不存在。");
        if (command.SequenceLength is < 1 or > 9) throw new PdmRuleException("流水位数必须在1到9之间。");
        if (command.AllowCreate && command.SequenceLength != 7)
            throw new PdmRuleException("开放创建的料品分类必须使用统一的7位流水号。");
        if (command.AllowCreate && command.PdmKind is null) throw new PdmRuleException("开放创建前必须选择PLM业务分类。");
        if (command.AllowCreate && (!command.IsVisible || !command.IsActive)) throw new PdmRuleException("只有可见且有效的分类才能开放创建。");
        var prefix = Clean(command.NumberPrefix) ?? code;
        if (prefix.Length > 40) throw new PdmRuleException("编号前缀不能超过40个字符。");
        var counterScope = Clean(command.CounterScope) ?? code;
        if (counterScope.Length > 40) throw new PdmRuleException("流水范围不能超过40个字符。");
        var now = timeProvider.GetUtcNow();
        var category = new MaterialCategory(
            code,
            Required(command.Name, "分类名称"),
            parentCode,
            Clean(command.U9CategoryId),
            command.PdmKind,
            command.DefaultSupplyMode,
            command.AllowCreate,
            command.IsVisible,
            command.IsActive,
            prefix,
            command.SequenceLength,
            counterScope,
            command.SortOrder,
            actor,
            now,
            command.ExpectedRowVersion ?? 1);
        var saved = await materials.SaveCategoryAsync(category, command.ExpectedRowVersion, cancellationToken);
        await AuditAsync(actor, "material.category.save", saved.Code,
            $"维护U9C对应分类：{saved.Code} · {saved.Name}；创建：{(saved.AllowCreate ? "开放" : "屏蔽")}", cancellationToken);
        return saved;
    }

    public async Task<MaterialCategory> CalibrateCategoryCounterAsync(
        string categoryCode,
        CalibrateMaterialCategoryCounterCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var category = await materials.FindCategoryAsync(Required(categoryCode, "分类编码"), cancellationToken)
            ?? throw new PdmNotFoundException("料品分类不存在。");
        var lastMaterialCode = Required(command.LastMaterialCode, "U9C末位料号");
        if (!lastMaterialCode.StartsWith(category.NumberPrefix, StringComparison.OrdinalIgnoreCase)
            || lastMaterialCode.Length != category.NumberPrefix.Length + category.SequenceLength)
            throw new PdmRuleException($"U9C末位料号必须符合 {category.NumberPrefix} + {category.SequenceLength}位流水。");
        var suffix = lastMaterialCode[category.NumberPrefix.Length..];
        if (suffix.Any(character => !char.IsDigit(character)) || !long.TryParse(suffix, out var value))
            throw new PdmRuleException("U9C末位料号的流水部分必须全部为数字。");
        if (value < category.CurrentSequence)
            throw new PdmRuleException($"流水不能回退；当前值为 {category.CurrentSequence.ToString($"D{category.SequenceLength}")}。");

        var saved = await materials.AdvanceCategoryCounterAsync(category, value, cancellationToken);
        await AuditAsync(actor, "material.category.counter-calibrate", saved.Code,
            $"按U9C末位料号校准分类流水：{saved.Code}；末位：{lastMaterialCode}；下一个：{saved.NumberPrefix}{(saved.CurrentSequence + 1).ToString($"D{saved.SequenceLength}")}", cancellationToken);
        return saved;
    }

    public async Task<U9MaterialIntegrationSettings> GetIntegrationSettingsAsync(string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        return ToSettings(await materials.GetIntegrationConfigurationAsync(cancellationToken));
    }

    public async Task<U9MaterialIntegrationSettings> UpdateIntegrationSettingsAsync(UpdateU9MaterialIntegrationCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequirePermissionAsync(actor, role, PermissionCodes.StorageSettingsManage, cancellationToken);
        var baseUrl = command.BaseUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new PdmRuleException("U9C地址必须是有效的HTTP或HTTPS地址。");
        var existing = await materials.GetIntegrationConfigurationAsync(cancellationToken);
        var ciphertext = string.IsNullOrWhiteSpace(command.ClientSecret)
            ? existing.ClientSecretCiphertext
            : secretProtector.Protect(command.ClientSecret.Trim());
        var createPath = NormalizeContractPath(command.ItemCreatePath, U9MaterialContract.CreatePath, "料品创建");
        var queryPath = NormalizeContractPath(command.ItemQueryPath, U9MaterialContract.QueryPath, "料品查询");
        var modifyPath = NormalizeContractPath(command.ItemModifyPath ?? U9MaterialContract.ModifyPath, U9MaterialContract.ModifyPath, "料品修改");
        var deletePath = NormalizeContractPath(command.ItemDeletePath ?? U9MaterialContract.DeletePath, U9MaterialContract.DeletePath, "料品删除");
        var customerQueryPath = NormalizeContractPath(command.CustomerQueryPath ?? U9MaterialContract.CustomerReferencePath, U9MaterialContract.CustomerReferencePath, "客户查询");
        var bomCreatePath = NormalizeContractPath(command.BomCreatePath ?? U9BomContract.CreatePath, U9BomContract.CreatePath, "BOM创建");
        var bomQueryPath = NormalizeContractPath(command.BomQueryPath ?? U9BomContract.QueryPath, U9BomContract.QueryPath, "BOM查询");
        var bomModifyPath = NormalizeContractPath(command.BomModifyPath ?? U9BomContract.ModifyPath, U9BomContract.ModifyPath, "BOM修改");
        var bomDeletePath = NormalizeContractPath(command.BomDeletePath ?? U9BomContract.DeletePath, U9BomContract.DeletePath, "BOM删除");
        var bomBatchUnapprovePath = NormalizeContractPath(command.BomBatchUnapprovePath ?? U9BomContract.BatchUnApprovePath, U9BomContract.BatchUnApprovePath, "BOM弃审");
        var bomBipQueryPagePath = NormalizeContractPath(command.BomBipQueryPagePath ?? U9BomContract.BipQueryPagePath, U9BomContract.BipQueryPagePath, "BOM记录定位");
        if (command.WriteEnabled && string.IsNullOrWhiteSpace(ciphertext))
            throw new PdmRuleException("启用U9C真实写入前必须保存应用密钥。");
        var configuration = new U9MaterialIntegrationConfiguration(
            baseUrl,
            Required(command.EnterpriseCode, "企业编码"),
            Required(command.OrganizationCode, "组织编码"),
            Required(command.UserCode, "用户编码"),
            Required(command.ClientId, "应用ID"),
            ciphertext,
            createPath,
            queryPath,
            command.WriteEnabled,
            actor,
            timeProvider.GetUtcNow(),
            modifyPath,
            deletePath,
            new Dictionary<string, string>(),
            customerQueryPath,
            bomCreatePath,
            bomQueryPath,
            bomModifyPath,
            bomDeletePath,
            bomBatchUnapprovePath,
            bomBipQueryPagePath);
        var saved = await materials.SaveIntegrationConfigurationAsync(configuration, cancellationToken);
        await AuditAsync(actor, "u9.material-integration.update", "u9-material", $"更新U9C料品集成配置：{saved.BaseUrl}；应用：{saved.ClientId}；真实写入：{(saved.WriteEnabled ? "开启" : "关闭")}", cancellationToken);
        return ToSettings(saved);
    }

    private static PdmMaterial Normalize(Guid id, SaveMaterialCommand command, PdmMaterial? existing, string actor, DateTimeOffset now, string categoryCode)
    {
        var code = existing?.MaterialCode ?? string.Empty;
        var name = Required(command.Name, "物料名称");
        var unit = U9UnitCatalog.Normalize(command.UnitCode);
        var selectionAdvice = Clean(command.SelectionAdvice);
        if (name.Length > 300) throw new PdmRuleException("物料名称不能超过300个字符。");
        if (command.Weight is <= 0) throw new PdmRuleException("重量必须大于0。");
        if (selectionAdvice?.Length > 1000) throw new PdmRuleException("选型建议不能超过1000个字符。");
        if (command.ReferencePrice is < 0) throw new PdmRuleException("参考价格不能小于0。");
        return new PdmMaterial(
            id,
            code,
            name,
            command.Kind,
            command.SupplyMode,
            unit,
            Clean(command.Specification),
            Clean(command.Material),
            Clean(command.Remark),
            Clean(command.Brand),
            Clean(command.SurfaceTreatment),
            command.Weight,
            command.Weight is null ? null : Clean(command.WeightUnit) ?? "kg",
            existing?.SourceBomItemId,
            existing?.ApprovalStatus ?? MaterialApprovalStatus.Draft,
            existing?.ApprovedBy,
            existing?.ApprovedAt,
            existing?.U9CategoryCode,
            existing?.U9ItemId,
            existing?.U9ItemCode,
            existing?.SyncStatus ?? MaterialSyncStatus.NotQueued,
            existing?.CreatedBy ?? actor,
            existing?.CreatedAt ?? now,
            actor,
            now,
            existing?.RowVersion ?? 1,
            categoryCode,
            existing?.IsArchived ?? false,
            existing?.ArchivedBy,
            existing?.ArchivedAt,
            existing?.U9SyncConfirmed ?? false,
            PurchaseLink: NormalizeHttpLink(command.PurchaseLink, "料品采购链接"),
            SelectionAdvice: selectionAdvice,
            ReferencePrice: command.ReferencePrice,
            Model3DLink: NormalizeHttpLink(command.Model3DLink, "3D链接"),
            DocumentLink: NormalizeHttpLink(command.DocumentLink, "资料链接"),
            IsRecommended: command.IsRecommended,
            CoverImageAttachmentId: existing?.CoverImageAttachmentId,
            SourceSystem: existing?.SourceSystem ?? MaterialDataSource.Pdm,
            MasterOwner: existing?.MasterOwner ?? MaterialMasterOwner.Pdm,
            LastU9SyncedAt: existing?.LastU9SyncedAt)
        {
            U9ReconciliationMessage = existing?.U9ReconciliationMessage,
            U9ReconciledAt = existing?.U9ReconciledAt,
            U9IsEffective = existing?.U9IsEffective
        };
    }

    private static void ValidateForApproval(PdmMaterial material)
    {
        _ = Required(material.MaterialCode, "PLM物料编码");
        ValidateMaterialApprovalFields(material);
    }

    private static void ValidateMaterialApprovalFields(PdmMaterial material)
    {
        _ = Required(material.Name, "物料名称");
        _ = Required(material.UnitCode, "计量单位");
        if (material.Kind == MaterialKind.Standard && string.IsNullOrWhiteSpace(material.Specification))
            throw new PdmRuleException("机械外购件批准前必须填写规格。");
        if (material.Kind == MaterialKind.NonStandard && string.IsNullOrWhiteSpace(material.Material))
            throw new PdmRuleException("非标机加件批准前必须填写材质。");
    }

    private static void ValidateSupplyMode(PdmMaterial material, MaterialCategoryRule rule)
    {
        if ((material.Kind is MaterialKind.Electrical or MaterialKind.Standard) && material.SupplyMode != MaterialSupplyMode.Purchase)
            throw new PdmRuleException($"{rule.U9CategoryName}的默认供给方式必须是采购。");
        // 非标件（非标机加件）在U9C按“采购件”建立，因此允许采购；自制/委外仍可用于部分自制或外协机加件。
    }

    private async Task<MaterialCategoryRule> RequireEnabledCategoryRuleAsync(MaterialKind kind, CancellationToken cancellationToken)
    {
        var rule = await materials.FindCategoryRuleAsync(kind, cancellationToken)
            ?? throw new PdmRuleException("物料分类尚未配置U9C映射规则。");
        if (!rule.IsEnabled) throw new PdmRuleException("物料分类的U9C映射规则已停用。");
        return rule;
    }

    private async Task<MaterialCategory> RequireCreatableCategoryAsync(string? categoryCode, MaterialKind kind, CancellationToken cancellationToken, bool allowCategoryKindOverride = false)
    {
        if (string.IsNullOrWhiteSpace(categoryCode))
        {
            var legacy = await RequireEnabledCategoryRuleAsync(kind, cancellationToken);
            categoryCode = legacy.U9CategoryCode;
        }
        var category = await materials.FindCategoryAsync(categoryCode.Trim(), cancellationToken)
            ?? throw new PdmRuleException("料品分类不存在或尚未从U9C同步。");
        if (!category.IsActive) throw new PdmRuleException("料品分类已停用。");
        if (!category.IsVisible) throw new PdmRuleException("料品分类在PLM中已屏蔽。");
        if (!category.AllowCreate) throw new PdmRuleException("料品分类未开放创建。");
        if (!allowCategoryKindOverride && category.PdmKind is not null && category.PdmKind != kind)
            throw new PdmRuleException($"料品分类 {category.Code} 仅允许创建{category.PdmKind}类型料品。");
        return category;
    }

    private static string Required(string? value, string field)
    {
        var normalized = value?.Trim();
        if (string.IsNullOrWhiteSpace(normalized)) throw new PdmRuleException($"{field}不能为空。");
        return normalized;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeHttpLink(string? value, string field)
    {
        var normalized = Clean(value);
        if (normalized is null) return null;
        if (normalized.Length > 2048) throw new PdmRuleException($"{field}不能超过2048个字符。");
        if (!Uri.TryCreate(normalized, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new PdmRuleException($"{field}必须是有效的HTTP或HTTPS地址。");
        return normalized;
    }

    private static string NormalizeContractPath(string value, string expected, string field)
    {
        var normalized = Required(value, $"{field}接口路径");
        if (!string.Equals(normalized, expected, StringComparison.OrdinalIgnoreCase))
            throw new PdmRuleException($"{field}接口路径必须是官方合同 {expected}。");
        return expected;
    }

    private async Task RequirePermissionAsync(string actor, UserRole role, string permissionCode, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, permissionCode, cancellationToken)) throw new UnauthorizedAccessException("当前角色无权执行此操作。");
    }

    private async Task RequireAnyPermissionAsync(string actor, UserRole role, IReadOnlyList<string> permissionCodes, CancellationToken cancellationToken)
    {
        foreach (var permissionCode in permissionCodes)
            if (await repository.HasUserPermissionAsync(actor, role, permissionCode, cancellationToken)) return;
        throw new UnauthorizedAccessException("当前角色无权查看料品资料。");
    }

    private Task AuditAsync(string actor, string action, object entityId, string detail, CancellationToken cancellationToken) =>
        repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action, nameof(PdmMaterial), entityId.ToString() ?? string.Empty, detail), cancellationToken);

    private static U9MaterialIntegrationSettings ToSettings(U9MaterialIntegrationConfiguration configuration) => new(
        configuration.BaseUrl,
        configuration.EnterpriseCode,
        configuration.OrganizationCode,
        configuration.UserCode,
        configuration.ClientId,
        !string.IsNullOrWhiteSpace(configuration.ClientSecretCiphertext),
        configuration.ItemCreatePath,
        configuration.ItemQueryPath,
        configuration.WriteEnabled,
        configuration.UpdatedBy,
        configuration.UpdatedAt,
        configuration.ItemModifyPath,
        configuration.ItemDeletePath,
        configuration.UnitCodeMappings ?? new Dictionary<string, string>(),
        configuration.CustomerQueryPath,
        configuration.BomCreatePath,
        configuration.BomQueryPath,
        configuration.BomModifyPath,
        configuration.BomDeletePath,
        configuration.BomBatchUnapprovePath,
        configuration.BomBipQueryPagePath);
}
