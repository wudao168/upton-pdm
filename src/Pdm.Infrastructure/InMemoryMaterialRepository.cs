using System.Collections.Concurrent;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class InMemoryMaterialRepository : IMaterialRepository
{
    private readonly object gate = new();
    private readonly IPdmRepository? projectRepository;
    private readonly InMemoryMaterialBrandRepository? brandRepository;
    private readonly ConcurrentDictionary<Guid, PdmMaterial> materials = new();
    private readonly ConcurrentDictionary<Guid, MaterialSyncTask> tasks = new();
    private readonly ConcurrentDictionary<Guid, MaterialSyncBatch> syncBatches = new();
    private readonly Dictionary<Guid, Guid> bomHeaderSyncApplications = new();
    private readonly ConcurrentDictionary<Guid, MaterialAttachment> attachments = new();
    private readonly ConcurrentDictionary<Guid, Guid> bomLinks = new();
    private readonly ConcurrentDictionary<Guid, MaterialCodeApplication> applications = new();
    private readonly ConcurrentDictionary<Guid, (MaterialCodeWorkflowState State, string Message)> applicationWorkflows = new();
    private readonly ConcurrentDictionary<MaterialKind, MaterialCategoryRule> rules = new();
    private readonly ConcurrentDictionary<string, MaterialCategory> categories = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> materialCodeCounters = new(StringComparer.OrdinalIgnoreCase);
    private long materialCodeStartSequence = 1_000_000;
    private IReadOnlyList<MaterialApprovalRule> materialApprovalRules = [];
    private IReadOnlyList<MaterialDuplicateRule> materialDuplicateRules = [];
    private U9MaterialFullSyncRun? latestFullSyncRun;
    private U9MaterialIntegrationConfiguration configuration = new(
        "http://10.7.7.188/U9", "01", "7", "pdm", "PDM", string.Empty,
        U9MaterialContract.CreatePath, U9MaterialContract.QueryPath, false, "system", DateTimeOffset.UnixEpoch,
        UnitCodeMappings: new Dictionary<string, string>());

    public InMemoryMaterialRepository(TimeProvider timeProvider, IPdmRepository? projectRepository = null, IMaterialBrandRepository? brandRepository = null)
    {
        this.projectRepository = projectRepository;
        this.brandRepository = brandRepository as InMemoryMaterialBrandRepository;
        if (projectRepository is InMemoryPdmRepository projects) projects.MaterialApplications = this;
        var now = timeProvider.GetUtcNow();
        rules[MaterialKind.Electrical] = new(MaterialKind.Electrical, "0101", "电气外购件", MaterialSupplyMode.Purchase, true, "system", now);
        rules[MaterialKind.Standard] = new(MaterialKind.Standard, "0102", "机械外购件", MaterialSupplyMode.Purchase, true, "system", now);
        rules[MaterialKind.NonStandard] = new(MaterialKind.NonStandard, "0204", "非标机加件", MaterialSupplyMode.Manufacture, true, "system", now);
        categories["01"] = Category("01", "原材料", null, null, false, now, 10);
        categories["0101"] = Category("0101", "电气外购件", "01", MaterialKind.Electrical, true, now, 11);
        categories["0102"] = Category("0102", "机械外购件", "01", MaterialKind.Standard, true, now, 12);
        categories["0104"] = Category("0104", "生产辅料", "01", null, false, now, 14);
        categories["02"] = Category("02", "半成品", null, null, false, now, 20);
        categories["0201"] = Category("0201", "夹具", "02", MaterialKind.Product, true, now, 21);
        categories["0204"] = Category("0204", "非标机加件", "02", MaterialKind.NonStandard, true, now, 24);
        categories["03"] = Category("03", "产成品", null, null, false, now, 30);
        categories["0301"] = Category("0301", "产线", "03", MaterialKind.Product, true, now, 31);
        categories["0302"] = Category("0302", "设备", "03", MaterialKind.Product, true, now, 32);
    }

    public Task<IReadOnlyList<string>> ListMaterialBrandsAsync(string? query, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(materials.Values.Where(item => !item.IsArchived)
            .Select(item => item.Brand?.Trim()).Where(brand => !string.IsNullOrWhiteSpace(brand))
            .Select(brand => brand!).Where(brand => string.IsNullOrWhiteSpace(query) || brand.Contains(query.Trim(), StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(brand => brand, StringComparer.OrdinalIgnoreCase).Take(50).ToArray());

    public Task<IReadOnlyList<PdmMaterial>> ListMaterialsAsync(string? query, string? categoryCode, bool includeArchived, int limit, CancellationToken cancellationToken)
    {
        var normalized = query?.Trim();
        var result = materials.Values
            .Where(item => includeArchived || !item.IsArchived)
            .Where(item => string.IsNullOrWhiteSpace(categoryCode) || string.Equals(item.CategoryCode, categoryCode.Trim(), StringComparison.OrdinalIgnoreCase))
            .Where(item => string.IsNullOrWhiteSpace(normalized) || new[] { item.MaterialCode, item.Name, item.Specification, item.Material, item.Brand }
                .Any(value => value?.Contains(normalized, StringComparison.OrdinalIgnoreCase) == true))
            .OrderByDescending(item => item.IsRecommended)
            .ThenByDescending(item => (item.SourceBomItemId is null ? 0 : 1) + bomLinks.Values.Count(value => value == item.Id))
            .ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Clamp(limit, 1, 500))
            .Select(WithCounts)
            .ToArray();
        return Task.FromResult<IReadOnlyList<PdmMaterial>>(result);
    }

    public async Task<MaterialPage> ListMaterialPageAsync(
        string? query,
        string? categoryCode,
        string? brand,
        bool includeArchived,
        int page,
        int pageSize,
        CancellationToken cancellationToken,
        string? createdAtOrder = null, bool ordinaryOnly = false, string? sortBy = null, string? sortOrder = null,
        MaterialPickerFilter? picker = null, MaterialFieldFilter? fields = null)
    {
        var search = MaterialKeywordSearch.Parse(query);
        var normalizedCategory = categoryCode?.Trim();
        var normalizedBrand = brand?.Trim();
        var headers = ordinaryOnly ? (await ListBomHeaderMaterialLinksAsync(cancellationToken)).Select(link => link.MaterialId).ToHashSet() : [];
        var filtered = materials.Values
            .Where(item => !headers.Contains(item.Id))
            .Where(item => (picker is null && includeArchived) || !item.IsArchived)
            .Where(item => string.IsNullOrWhiteSpace(normalizedCategory)
                || (item.CategoryCode?.StartsWith(normalizedCategory, StringComparison.OrdinalIgnoreCase) ?? false))
            .Where(item => picker is not null || string.IsNullOrWhiteSpace(normalizedBrand)
                || string.Equals(item.Brand, normalizedBrand, StringComparison.OrdinalIgnoreCase));
        if (fields is { Name: not null } or { Specification: not null } or { Code: not null }) filtered = filtered.Where(fields.Matches);
        if (picker is not null) filtered = filtered.Where(item => item.ApprovalStatus == MaterialApprovalStatus.Approved
            && (picker.BomKind is { } kind ? item.Kind == kind : item.U9SyncConfirmed));
        Dictionary<Guid, int>? ranks = null;
        if (!search.IsEmpty)
        {
            ranks = new();
            var matches = new List<PdmMaterial>();
            foreach (var material in filtered)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rank = search.Rank(material);
                if (rank == MaterialKeywordSearch.NoMatch) continue;
                ranks.Add(material.Id, rank);
                matches.Add(material);
            }
            filtered = matches;
        }
        string[]? brands = null;
        if (picker is not null)
        {
            brands = MaterialPickerFilter.SortBrandOptions(filtered.Select(item => item.Brand));
            filtered = filtered.Where(item => picker.MatchesBrand(item.Brand, normalizedBrand));
        }
        var effectiveSortBy = string.IsNullOrWhiteSpace(sortBy) ? (string.IsNullOrWhiteSpace(createdAtOrder) ? null : "createdAt") : sortBy;
        var effectiveSortOrder = string.IsNullOrWhiteSpace(sortOrder) ? createdAtOrder : sortOrder;
        var ordered = (effectiveSortBy, effectiveSortOrder) switch
        {
            ("materialCode", "asc") => filtered.OrderBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("materialCode", "desc") => filtered.OrderByDescending(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("name", "asc") => filtered.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("name", "desc") => filtered.OrderByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("specification", "asc") => filtered.OrderBy(item => item.Specification, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("specification", "desc") => filtered.OrderByDescending(item => item.Specification, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("brand", "asc") => filtered.OrderBy(item => item.Brand, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("brand", "desc") => filtered.OrderByDescending(item => item.Brand, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("createdBy", "asc") => filtered.OrderBy(item => item.CreatedBy, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("createdBy", "desc") => filtered.OrderByDescending(item => item.CreatedBy, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("createdAt", "asc") => filtered.OrderBy(item => item.CreatedAt).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            ("createdAt", "desc") => filtered.OrderByDescending(item => item.CreatedAt).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Id),
            _ => filtered.OrderByDescending(item => item.ApprovalStatus == MaterialApprovalStatus.Draft && !item.IsArchived)
            .ThenByDescending(item => item.ApprovalStatus == MaterialApprovalStatus.Draft && !item.IsArchived ? item.CreatedAt : (DateTimeOffset?)null)
            .ThenByDescending(item => item.IsRecommended)
            .ThenByDescending(item => (item.SourceBomItemId is null ? 0 : 1) + bomLinks.Values.Count(value => value == item.Id))
            .ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase)
        };
        var all = (ranks is null ? ordered : ordered.OrderByDescending(item => ranks[item.Id])).ToArray();
        var normalizedPageSize = Math.Clamp(pageSize, 1, 200);
        var normalizedPage = Math.Max(page, 1);
        var offset = (long)(normalizedPage - 1) * normalizedPageSize;
        var items = all
            .Skip((int)Math.Min(offset, all.Length))
            .Take(normalizedPageSize)
            .Select(WithCounts)
            .ToArray();
        return new MaterialPage(items, all.Length, normalizedPage, normalizedPageSize, brands);
    }

    public async Task<IReadOnlyList<BomHeaderMaterialLink>> ListBomHeaderMaterialLinksAsync(CancellationToken cancellationToken)
    {
        var links = applications.Values.Where(a => a.MaterialId is not null && a.BomItemId is null && a.BomHeaderKind is not null)
            .Select(a => new BomHeaderMaterialLink(a.MaterialId!.Value, a.ProjectId, a.BomHeaderKind!.Value)).ToList();
        if (projectRepository is not null)
            foreach (var project in await projectRepository.ListProjectsAsync(cancellationToken))
            {
                links.AddRange((await projectRepository.ListProjectBomHeaderBindingsAsync(project.Id, cancellationToken))
                    .Select(b => new BomHeaderMaterialLink(b.MaterialId, b.ProjectId, b.Kind)));
                links.AddRange((await projectRepository.ListBomVersionsAsync(project.Id, null, cancellationToken))
                    .Where(v => v.MotherMaterialId is not null && v.Kind != BomKind.Unclassified)
                    .Select(v => new BomHeaderMaterialLink(v.MotherMaterialId!.Value, v.ProjectId, Enum.Parse<ProjectBomHeaderKind>(v.Kind.ToString()))));
            }
        return links.Distinct().ToArray();
    }

    public Task<IReadOnlyList<PdmMaterial>> ListPendingMasterMaterialsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmMaterial>>(materials.Values
            .Where(item => item.ApprovalStatus == MaterialApprovalStatus.Draft && !item.IsArchived && item.SourceBomItemId is null
                && !applications.Values.Any(application => application.MaterialId == item.Id))
            .OrderByDescending(item => item.CreatedAt).ThenBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .Select(WithCounts).ToArray());

    public Task<PdmMaterial?> FindMaterialAsync(Guid materialId, CancellationToken cancellationToken) =>
        Task.FromResult(materials.TryGetValue(materialId, out var material) ? WithCounts(material) : null);

    public Task<IReadOnlyDictionary<Guid, PdmMaterial>> FindMaterialsByIdsAsync(IReadOnlyCollection<Guid> materialIds, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var requested = materialIds.ToHashSet();
        var result = new Dictionary<Guid, PdmMaterial>();
        if (requested.Count == 0) return Task.FromResult<IReadOnlyDictionary<Guid, PdmMaterial>>(result);
        var files = attachments.Values.Where(attachment => requested.Contains(attachment.MaterialId)).ToLookup(attachment => attachment.MaterialId);
        var links = bomLinks.Values.Where(requested.Contains).GroupBy(id => id).ToDictionary(group => group.Key, group => group.Count());
        foreach (var id in requested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (materials.TryGetValue(id, out var material)) result.Add(id, WithCounts(material, files[id], links.GetValueOrDefault(id)));
        }
        return Task.FromResult<IReadOnlyDictionary<Guid, PdmMaterial>>(result);
    }

    public Task<PdmMaterial?> FindMaterialByCodeAsync(string materialCode, CancellationToken cancellationToken) =>
        Task.FromResult(materials.Values.FirstOrDefault(item => item.MaterialCode.Equals(materialCode, StringComparison.OrdinalIgnoreCase)));

    public Task<Guid?> FindMaterialSourceProjectAsync(Guid bomItemId, CancellationToken cancellationToken) =>
        Task.FromResult((projectRepository as InMemoryPdmRepository)?.FindMaterialSourceProject(bomItemId));

    public Task<IReadOnlyList<string>> FindUnconfirmedApplicationCodesAsync(IReadOnlyList<string> codes, CancellationToken ct)
    {
        var requested = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (gate)
            return Task.FromResult<IReadOnlyList<string>>(applications.Values
                .Where(a => a.Status == MaterialCodeApplicationStatus.Approved && a.BomItemId.HasValue && a.MaterialCode is not null
                    && requested.Contains(a.MaterialCode) && (a.MaterialId is not Guid id || !materials.TryGetValue(id, out var master)
                        || !string.Equals(master.MaterialCode, a.MaterialCode, StringComparison.OrdinalIgnoreCase)
                        || !master.U9SyncConfirmed || string.IsNullOrWhiteSpace(master.U9ItemCode)))
                .Select(a => a.MaterialCode!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray());
    }

    public Task<IReadOnlyList<PdmMaterial>> FindMaterialsByCodesAsync(IReadOnlyList<string> materialCodes, CancellationToken cancellationToken)
    {
        var requested = materialCodes.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return Task.FromResult<IReadOnlyList<PdmMaterial>>(materials.Values.Where(item => requested.Contains(item.MaterialCode)).ToArray());
    }

    public Task<IReadOnlyList<PdmMaterial>> FindMaterialsByDuplicateFieldsAsync(
        string? name,
        string? specification,
        string? brand,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken)
    {
        var result = materials.Values
            .Where(item => fields.All(field => field.ToUpperInvariant() switch
            {
                "NAME" => SameDuplicateValue(item.Name, name),
                "SPECIFICATION" => SameDuplicateValue(item.Specification, specification),
                "BRAND" => SameDuplicateValue(item.Brand, brand),
                _ => false
            }))
            .OrderBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .Select(WithCounts)
            .ToArray();
        return Task.FromResult<IReadOnlyList<PdmMaterial>>(result);

        static bool SameDuplicateValue(string? left, string? right) =>
            !string.IsNullOrWhiteSpace(left)
            && !string.IsNullOrWhiteSpace(right)
            && string.Equals(left.Trim(), right.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    public Task<IReadOnlyDictionary<Guid, string>> FindMaterialCodesBySourceBomItemsAsync(IReadOnlyList<Guid> bomItemIds, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var result = new Dictionary<Guid, string>();
            foreach (var id in bomItemIds.Distinct())
            {
                var material = bomLinks.TryGetValue(id, out var materialId) ? materials.GetValueOrDefault(materialId)
                    : materials.Values.FirstOrDefault(item => item.SourceBomItemId == id);
                if (material is not null) result[id] = material.U9ItemCode ?? material.MaterialCode;
            }
            return Task.FromResult<IReadOnlyDictionary<Guid, string>>(result);
        }
    }

    public Task<PdmMaterial?> FindMaterialBySourceBomItemAsync(Guid bomItemId, CancellationToken cancellationToken) =>
        Task.FromResult(bomLinks.TryGetValue(bomItemId, out var materialId) ? materials.GetValueOrDefault(materialId)
            : materials.Values.FirstOrDefault(item => item.SourceBomItemId == bomItemId));

    public Task<IReadOnlyList<MaterialAttachment>> ListMaterialAttachmentsAsync(Guid materialId, MaterialAttachmentKind? kind, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialAttachment>>(attachments.Values
            .Where(item => item.MaterialId == materialId && !item.IsRemoved && (kind is null || item.Kind == kind))
            .OrderByDescending(item => item.UploadedAt)
            .ToArray());

    public Task<MaterialAttachment?> FindMaterialAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken) =>
        Task.FromResult(attachments.GetValueOrDefault(attachmentId));

    public Task<IReadOnlyDictionary<Guid, MaterialAttachment>> FindMaterialAttachmentsByIdsAsync(IReadOnlyCollection<Guid> attachmentIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, MaterialAttachment>();
        foreach (var id in attachmentIds.Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (attachments.TryGetValue(id, out var attachment)) result.Add(id, attachment);
        }
        return Task.FromResult<IReadOnlyDictionary<Guid, MaterialAttachment>>(result);
    }

    public Task<MaterialAttachment> CreateMaterialAttachmentAsync(MaterialAttachment attachment, CancellationToken cancellationToken)
    {
        lock (gate)
        {
        if (!materials.ContainsKey(attachment.MaterialId)) throw new PdmNotFoundException("料品主档不存在。");
        if (attachment.Kind is MaterialAttachmentKind.Drawing2D or MaterialAttachmentKind.Model3D)
            attachment = attachment with { VersionNumber = attachments.Values.Where(item => item.MaterialId == attachment.MaterialId && item.Kind == attachment.Kind).Select(item => item.VersionNumber).DefaultIfEmpty().Max() + 1 };
        if (!attachments.TryAdd(attachment.Id, attachment)) throw new PdmConflictException("料品附件已经存在。");
        return Task.FromResult(attachment);
        }
    }

    public Task<bool> DeleteMaterialAttachmentAsync(Guid materialId, Guid attachmentId, CancellationToken cancellationToken)
    {
        lock (gate)
        {
        if (!materials.TryGetValue(materialId, out var material) || material.IsArchived
            || !attachments.TryGetValue(attachmentId, out var attachment) || attachment.MaterialId != materialId
            || attachment.IsRemoved || attachment.Kind != MaterialAttachmentKind.Document)
            return Task.FromResult(false);
        attachments[attachmentId] = attachment with { IsRemoved = true };
        return Task.FromResult(true);
        }
    }

    public Task<MaterialAttachment> EnableMaterialAttachmentAsync(Guid materialId, Guid attachmentId, Guid? expectedEnabledId, string actor, DateTimeOffset at, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(materialId, out var material) || material.IsArchived) throw new PdmRuleException("料品不存在或已停用。");
            if (!attachments.TryGetValue(attachmentId, out var file) || file.MaterialId != materialId || file.IsRemoved
                || file.Kind is not (MaterialAttachmentKind.Drawing2D or MaterialAttachmentKind.Model3D)) throw new PdmRuleException("只能启用当前料品的2D或3D版本。");
            var current = attachments.Values.SingleOrDefault(item => item.MaterialId == materialId && item.Kind == file.Kind && item.IsEnabled);
            if (current?.Id != expectedEnabledId) throw new PdmConflictException("启用版本已被其他人员修改，请刷新核对后重新选择。");
            if (current is not null) attachments[current.Id] = current with { IsEnabled = false };
            attachments[attachmentId] = file with { IsEnabled = true, EnabledBy = actor, EnabledAt = at };
            return Task.FromResult(attachments[attachmentId]);
        }
    }

    public Task<PdmMaterial> ReplaceMaterialImagesAsync(PdmMaterial material, IReadOnlyList<Guid> attachmentIds, long expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var current)) throw new PdmNotFoundException("料品主档不存在。");
            if (current.IsArchived || current.RowVersion != expectedRowVersion) throw new PdmConflictException("料品已停用或被其他用户修改，请刷新后重试。");
            var keep = attachmentIds.ToHashSet();
            if (keep.Any(id => !attachments.TryGetValue(id, out var image) || image.MaterialId != material.Id || image.Kind != MaterialAttachmentKind.CoverImage))
                throw new PdmConflictException("替换图片已变化，请刷新后重试。");
            var saved = current with { CoverImageAttachmentId = material.CoverImageAttachmentId, UpdatedBy = material.UpdatedBy, UpdatedAt = material.UpdatedAt, RowVersion = expectedRowVersion + 1 };
            materials[material.Id] = saved;
            foreach (var image in attachments.Values.Where(image => image.MaterialId == material.Id && image.Kind == MaterialAttachmentKind.CoverImage && !keep.Contains(image.Id)))
                attachments.TryRemove(image.Id, out _);
            return Task.FromResult(saved);
        }
    }

    public Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByNameAsync(string name, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmMaterial>>(materials.Values
            .Where(item => item.ApprovalStatus == MaterialApprovalStatus.Approved && !item.IsArchived
                && string.Equals(item.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ToArray());

    public Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsBySpecificationAsync(string specification, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmMaterial>>(materials.Values
            .Where(item => item.ApprovalStatus == MaterialApprovalStatus.Approved && !item.IsArchived)
            .Where(item => string.Equals(item.Specification?.Trim(), specification.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ToArray());

    public Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByBrandAndSpecificationAsync(string brand, string specification, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<PdmMaterial>>(materials.Values
            .Where(item => item.ApprovalStatus == MaterialApprovalStatus.Approved && !item.IsArchived)
            .Where(item => string.Equals(item.Brand?.Trim(), brand.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(item.Specification?.Trim(), specification.Trim(), StringComparison.OrdinalIgnoreCase))
            .OrderBy(item => item.MaterialCode, StringComparer.OrdinalIgnoreCase).ToArray());

    public Task<IReadOnlyList<MaterialCodeApplication>> ListMaterialCodeApplicationsAsync(Guid? projectId, MaterialCodeApplicationStatus? status, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialCodeApplication>>(applications.Values
            .Where(item => projectId is null || item.ProjectId == projectId)
            .Where(item => status is null || item.Status == status)
            .OrderByDescending(item => item.RequestedAt)
            .Select(EnrichApplication).ToArray());

    public Task<IReadOnlyList<MaterialCodeApplication>> ListApprovedMaterialCodeApplicationsForMaterialAsync(Guid materialId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialCodeApplication>>(applications.Values
            .Where(item => item.MaterialId == materialId && item.Status == MaterialCodeApplicationStatus.Approved)
            .OrderByDescending(item => item.RequestedAt).Select(EnrichApplication).ToArray());

    public Task<MaterialCodeApplication?> FindMaterialCodeApplicationAsync(Guid applicationId, CancellationToken cancellationToken) =>
        Task.FromResult(applications.TryGetValue(applicationId, out var application) ? EnrichApplication(application) : null);

    public Task<MaterialCodeApplication?> FindPendingMaterialCodeApplicationByBomItemAsync(Guid bomItemId, CancellationToken cancellationToken) =>
        Task.FromResult(applications.Values.Where(item => item.BomItemId == bomItemId && item.Status == MaterialCodeApplicationStatus.Pending)
            .OrderByDescending(item => item.RequestedAt).FirstOrDefault());

    public Task<MaterialCodeApplication> CreateMaterialCodeApplicationAsync(MaterialCodeApplication application, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (applications.Values.Any(item => item.Status == MaterialCodeApplicationStatus.Pending
                && ((application.BomItemId is not null && item.BomItemId == application.BomItemId)
                    || (application.BomHeaderKind is not null && item.ProjectId == application.ProjectId && item.BomHeaderKind == application.BomHeaderKind))))
                throw new PdmConflictException("该BOM物料已有待审批的料号申请。");
            applications[application.Id] = application;
            return Task.FromResult(application);
        }
    }

    public Task<MaterialCodeApplication> DecideMaterialCodeApplicationAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApplicationStatus status, string actor, string? comment, Guid? materialId, string? materialCode, DateTimeOffset decidedAt, CancellationToken cancellationToken, MaterialCodeApprovalSnapshot? approvalWorkflow = null, BomMaterialCodeWriteback? writeback = null)
    {
        if (writeback is null) return Task.FromResult(Decide(null));
        writeback.Validate(status, materialId, materialCode);
        if (writeback.Projects is not InMemoryPdmRepository projects)
            throw new PdmRuleException("项目仓库不支持在审批时回填料号。");
        MaterialCodeApplication? result = null;
        projects.WithBomLinkTargets([writeback.Item.Id], [writeback.Item], () => result = Decide(projects));
        return Task.FromResult(result!);

        MaterialCodeApplication Decide(InMemoryPdmRepository? target)
        {
            lock (gate)
            {
                if (!applications.TryGetValue(applicationId, out var current)) throw new PdmNotFoundException("料号申请不存在。");
                if (current.Status != MaterialCodeApplicationStatus.Pending || current.RowVersion != expectedRowVersion
                    || writeback is not null && (current.ProjectId != writeback.Item.ProjectId || current.BomItemId != writeback.Item.Id || current.BomHeaderKind is not null))
                    throw new PdmConflictException("料号申请已由其他标准化人员处理，请刷新后重试。");
                var saved = current with { ApprovalWorkflow = approvalWorkflow ?? current.ApprovalWorkflow, Status = status, DecidedBy = actor, DecidedAt = decidedAt, DecisionComment = comment, MaterialId = materialId, MaterialCode = materialCode, RowVersion = current.RowVersion + 1 };
                if (target is not null)
                {
                    target.UpdateBomMaterialCodeAsync(current.ProjectId, writeback!.Item.Id, materialCode!, cancellationToken).GetAwaiter().GetResult();
                    bomLinks[writeback.Item.Id] = materialId!.Value;
                }
                applications[applicationId] = saved;
                return saved;
            }
        }
    }

    public Task<MaterialCodeApplication> AdvanceMaterialCodeApprovalAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApprovalSnapshot approvalWorkflow, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!applications.TryGetValue(applicationId, out var current)) throw new PdmNotFoundException("料号申请不存在。");
            if (current.Status != MaterialCodeApplicationStatus.Pending || current.RowVersion != expectedRowVersion)
                throw new PdmConflictException("审批节点已由其他人处理，请刷新后重试。");
            var saved = current with { ApprovalWorkflow = approvalWorkflow, RowVersion = current.RowVersion + 1 };
            applications[applicationId] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task RecordMaterialCodeApplicationWorkflowAsync(
        Guid applicationId,
        MaterialCodeWorkflowState state,
        string actor,
        DateTimeOffset occurredAt,
        string detail,
        CancellationToken cancellationToken)
    {
        if (!applications.ContainsKey(applicationId)) throw new PdmNotFoundException("料号申请不存在。");
        applicationWorkflows[applicationId] = (state, detail);
        return Task.CompletedTask;
    }

    private MaterialCodeApplication EnrichApplication(MaterialCodeApplication application)
    {
        var material = application.MaterialId is Guid materialId ? materials.GetValueOrDefault(materialId) : null;
        var task = application.MaterialId is Guid linkedMaterialId
            ? tasks.Values.Where(item => item.MaterialId == linkedMaterialId && item.Status != MaterialSyncStatus.Superseded)
                .OrderByDescending(item => item.CreatedAt).FirstOrDefault()
            : null;
        var recorded = applicationWorkflows.GetValueOrDefault(application.Id);
        var state = application.Status switch
        {
            MaterialCodeApplicationStatus.Pending => MaterialCodeWorkflowState.PendingApproval,
            MaterialCodeApplicationStatus.Rejected => MaterialCodeWorkflowState.Rejected,
            MaterialCodeApplicationStatus.Withdrawn => MaterialCodeWorkflowState.Withdrawn,
            _ when recorded.State == MaterialCodeWorkflowState.Completed => MaterialCodeWorkflowState.Completed,
            _ when material?.U9SyncConfirmed != true => task?.Status is MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview
                ? MaterialCodeWorkflowState.MaterialSyncFailed
                : MaterialCodeWorkflowState.PendingMaterialSync,
            _ when application.BomHeaderKind is null => MaterialCodeWorkflowState.Completed,
            _ when recorded.State == MaterialCodeWorkflowState.BomSyncFailed => MaterialCodeWorkflowState.BomSyncFailed,
            _ => MaterialCodeWorkflowState.PendingBomSync
        };
        return application with
        {
            MaterialCode = material?.MaterialCode ?? application.MaterialCode,
            WorkflowState = state,
            SyncTaskId = task?.Id,
            SyncStatus = task?.Status,
            SyncError = task?.LastError,
            WorkflowMessage = string.IsNullOrWhiteSpace(recorded.Message) ? task?.LastError : recorded.Message
        };
    }

    public async Task<bool> HasMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken) =>
        await CountMaterialReferencesAsync(materialId, cancellationToken) > 0;

    public Task<int> CountMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken)
    {
        var sourceReference = materials.TryGetValue(materialId, out var material) && material.SourceBomItemId is not null ? 1 : 0;
        var headerReferences = (projectRepository as InMemoryPdmRepository)?.HeaderReferences(materialId) ?? 0;
        return Task.FromResult(sourceReference + bomLinks.Values.Count(value => value == materialId)
            + attachments.Values.Count(value => value.MaterialId == materialId)
            + applications.Values.Count(value => value.MaterialId == materialId) + headerReferences);
    }

    public Task<string> ReserveNextMaterialCodeAsync(MaterialCategory category, long minimumCurrentSequence, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var currentValue = Math.Max(materialCodeCounters.GetValueOrDefault(category.CounterScope), minimumCurrentSequence);
            var maximum = MaximumSequence(category.SequenceLength);
            if (currentValue >= maximum) throw new PdmRuleException($"分类 {category.Code} 的物料编码流水已用尽。");
            var nextValue = currentValue + 1;
            materialCodeCounters[category.CounterScope] = nextValue;
            return Task.FromResult($"{category.NumberPrefix}{nextValue.ToString($"D{category.SequenceLength}")}");
        }
    }

    public Task<long> GetMaterialCodeStartSequenceAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(materialCodeStartSequence);
    }

    public Task<long> SaveMaterialCodeStartSequenceAsync(long startSequence, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            materialCodeStartSequence = startSequence;
            return Task.FromResult(materialCodeStartSequence);
        }
    }

    public Task<IReadOnlyList<MaterialApprovalRule>> GetMaterialApprovalRulesAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(materialApprovalRules);
    }

    public Task<IReadOnlyList<MaterialApprovalRule>> SaveMaterialApprovalRulesAsync(IReadOnlyList<MaterialApprovalRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            materialApprovalRules = rules.ToArray();
            return Task.FromResult(materialApprovalRules);
        }
    }

    public Task<IReadOnlyList<MaterialDuplicateRule>> GetMaterialDuplicateRulesAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(materialDuplicateRules);
    }

    public Task<IReadOnlyList<MaterialDuplicateRule>> SaveMaterialDuplicateRulesAsync(IReadOnlyList<MaterialDuplicateRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            materialDuplicateRules = rules.Select(rule => rule with { Fields = rule.Fields.ToArray() }).ToArray();
            return Task.FromResult(materialDuplicateRules);
        }
    }

    public Task<PdmMaterial> CreateMaterialAsync(PdmMaterial material, MaterialCategory category, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (string.IsNullOrWhiteSpace(material.MaterialCode)) throw new PdmRuleException("物料编码尚未预留。");
            if (materials.ContainsKey(material.Id)) throw new PdmConflictException("该物料主档已存在，请刷新后重试。");
            if (materials.Values.Any(item => item.MaterialCode.Equals(material.MaterialCode, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("预留的PLM物料编码已被占用，请重试。");
            var saved = material with { CategoryCode = category.Code };
            materials[saved.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<IReadOnlyList<PdmMaterial>> CreateMaterialsAsync(IReadOnlyList<MaterialCreation> creations, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var saved = creations.Select(item => item.Material with { CategoryCode = item.Category.Code }).ToArray();
            if (saved.Any(item => string.IsNullOrWhiteSpace(item.MaterialCode))) throw new PdmRuleException("物料编码尚未预留。");
            if (saved.Select(item => item.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() != saved.Length
                || saved.Any(item => materials.Values.Any(existing => existing.MaterialCode.Equals(item.MaterialCode, StringComparison.OrdinalIgnoreCase))))
                throw new PdmConflictException("批量导入时预留的PLM物料编码或料品数据发生冲突，请重新预检后再试。");
            foreach (var material in saved) materials[material.Id] = material;
            return Task.FromResult<IReadOnlyList<PdmMaterial>>(saved);
        }
    }

    public Task<PdmMaterial> UpsertU9MaterialAsync(PdmMaterial material, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (material.SourceSystem != MaterialDataSource.U9C)
                throw new PdmRuleException("U9C对账资料必须标记原始来源。");
            var existing = materials.Values.FirstOrDefault(item => item.MaterialCode.Equals(material.MaterialCode, StringComparison.OrdinalIgnoreCase));
            var refreshed = MaterialMasterReconciliation.Merge(existing, material);
            materials[refreshed.Id] = refreshed;
            return Task.FromResult(refreshed);
        }
    }

    public Task<int> RecordMissingU9MaterialsAsync(
        string categoryCode,
        DateTimeOffset synchronizedSince,
        string actor,
        DateTimeOffset archivedAt,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? verifiedMissing = null)
    {
        lock (gate)
        {
            var affected = 0;
            foreach (var material in materials.Values.Where(item =>
                         (verifiedMissing is null || verifiedMissing.Contains(item.MaterialCode))
                         && (item.U9SyncConfirmed || item.SourceSystem == MaterialDataSource.U9C)
                         && string.Equals(item.CategoryCode, categoryCode, StringComparison.OrdinalIgnoreCase)
                         && (item.LastU9SyncedAt is null || item.LastU9SyncedAt < synchronizedSince)).ToArray())
            {
                materials[material.Id] = material with
                {
                    U9ReconciliationMessage = MaterialMasterReconciliation.MissingItem,
                    U9ReconciledAt = archivedAt,
                    U9IsEffective = null
                };
                affected++;
            }
            return Task.FromResult(affected);
        }
    }

    public Task MarkU9MaterialsObservedAsync(
        string categoryCode,
        IReadOnlyCollection<string> materialCodes,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        if (materialCodes.Count == 0) return Task.CompletedTask;
        var observedCodes = materialCodes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        lock (gate)
        {
            foreach (var material in materials.Values.Where(item =>
                         (item.U9SyncConfirmed || item.SourceSystem == MaterialDataSource.U9C)
                         && string.Equals(item.CategoryCode, categoryCode, StringComparison.OrdinalIgnoreCase)
                         && observedCodes.Contains(item.MaterialCode)).ToArray())
            {
                materials[material.Id] = material with { LastU9SyncedAt = material.LastU9SyncedAt > observedAt ? material.LastU9SyncedAt : observedAt };
            }
        }
        return Task.CompletedTask;
    }

    public Task<PdmMaterial> UpdateMaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            var saved = material with { MaterialCode = existing.MaterialCode, RowVersion = expectedRowVersion + 1 };
            materials[material.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    internal void ApplyStandardLibrarySpreadsheetMaterial(StandardLibrarySpreadsheetUpdate update)
    {
        lock (gate)
        {
            var material = update.Material;
            if (update.CreateMaster)
            {
                if (materials.Values.Any(value => value.MaterialCode.Equals(material.MaterialCode, StringComparison.OrdinalIgnoreCase)))
                    throw new PdmConflictException("料号已由其他操作建立，请重新预览。");
                materials[material.Id] = material with { SelectionAdvice = update.SelectionAdvice, UpdatedAt = update.At };
                return;
            }
            if (!materials.TryGetValue(material.Id, out var current) || current.RowVersion != material.RowVersion)
                throw new PdmConflictException("料品资料已修改，请重新预览。");
            StandardLibrarySpreadsheetRules.RequireEligible(current);
            materials[material.Id] = current with
            {
                SelectionAdvice = update.SelectionAdvice ?? current.SelectionAdvice,
                UpdatedBy = update.Actor,
                UpdatedAt = update.At,
                RowVersion = current.RowVersion + 1
            };
        }
    }

    public Task<PdmMaterial> UpdatePlmMetadataAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            var saved = existing with
            {
                SelectionAdvice = material.SelectionAdvice,
                ReferencePrice = material.ReferencePrice,
                Model3DLink = material.Model3DLink,
                DocumentLink = material.DocumentLink,
                IsRecommended = material.IsRecommended,
                CoverImageAttachmentId = material.CoverImageAttachmentId,
                UpdatedBy = material.UpdatedBy,
                UpdatedAt = material.UpdatedAt,
                RowVersion = expectedRowVersion + 1
            };
            materials[material.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<PdmMaterial> ClassifyU9MaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var existing) || existing.RowVersion != expectedRowVersion
                || existing is not { Kind: MaterialKind.Unclassified, SourceSystem: MaterialDataSource.U9C,
                    ApprovalStatus: MaterialApprovalStatus.Approved, IsArchived: false })
                throw new PdmConflictException("料品状态已变化，请刷新后再归类。");
            var saved = existing with { Kind = material.Kind, UpdatedBy = material.UpdatedBy, UpdatedAt = material.UpdatedAt,
                RowVersion = expectedRowVersion + 1 };
            materials[material.Id] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task LinkBomItemsAsync(IReadOnlyList<Guid> bomItemIds, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken, IReadOnlyList<BomItem>? expectedRows = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        void Write()
        {
            foreach (var id in bomItemIds) bomLinks[id] = materialId;
            (projectRepository as InMemoryPdmRepository)?.QueueValidationForBomItems(bomItemIds);
        }
        if (expectedRows is not null && projectRepository is InMemoryPdmRepository projects)
            projects.WithBomLinkTargets(bomItemIds, expectedRows, Write);
        else Write();
        return Task.CompletedTask;
    }

    public Task LinkBomItemAsync(Guid bomItemId, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken)
    {
        bomLinks[bomItemId] = materialId;
        (projectRepository as InMemoryPdmRepository)?.QueueValidationForBomItems([bomItemId]);
        return Task.CompletedTask;
    }

    public Task UnlinkBomItemAsync(Guid bomItemId, CancellationToken cancellationToken, BomItem? expectedRow = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        void Write()
        {
            bomLinks.TryRemove(bomItemId, out _);
            (projectRepository as InMemoryPdmRepository)?.QueueValidationForBomItems([bomItemId]);
        }
        if (expectedRow is not null && projectRepository is InMemoryPdmRepository projects)
            projects.WithBomLinkTargets([bomItemId], [expectedRow], Write);
        else Write();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MaterialCategory>> ListCategoriesAsync(bool includeHidden, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialCategory>>(categories.Values
            .Where(category => includeHidden || category.IsVisible)
            .Select(WithCurrentSequence)
            .OrderBy(category => category.SortOrder)
            .ThenBy(category => category.Code, StringComparer.OrdinalIgnoreCase)
            .ToArray());

    public Task<MaterialCategory?> FindCategoryAsync(string categoryCode, CancellationToken cancellationToken) =>
        Task.FromResult(categories.TryGetValue(categoryCode.Trim(), out var category) ? WithCurrentSequence(category) : null);

    public Task<MaterialCategory> SaveCategoryAsync(MaterialCategory category, long? expectedRowVersion, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (category.ParentCode is not null && !categories.ContainsKey(category.ParentCode))
                throw new PdmRuleException("上级料品分类不存在。");
            if (categories.TryGetValue(category.Code, out var existing))
            {
                if (expectedRowVersion is null || expectedRowVersion != existing.RowVersion)
                    throw new PdmConflictException("料品分类已被其他用户修改，请刷新后重试。");
                category = category with { RowVersion = existing.RowVersion + 1 };
            }
            else if (expectedRowVersion is not null)
            {
                throw new PdmNotFoundException("料品分类不存在。");
            }
            FreezeLegacySyncScope();
            categories[category.Code] = category with { CurrentSequence = 0 };
            return Task.FromResult(WithCurrentSequence(category));
        }
    }

    public Task<MaterialCategory> AdvanceCategoryCounterAsync(MaterialCategory category, long minimumValue, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var current = materialCodeCounters.GetValueOrDefault(category.CounterScope);
            materialCodeCounters[category.CounterScope] = Math.Max(current, minimumValue);
            return Task.FromResult(WithCurrentSequence(category));
        }
    }

    public Task<IReadOnlyList<MaterialCategoryRule>> ListCategoryRulesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialCategoryRule>>(rules.Values.OrderBy(rule => rule.U9CategoryCode).ToArray());

    public Task<MaterialCategoryRule?> FindCategoryRuleAsync(MaterialKind kind, CancellationToken cancellationToken) =>
        Task.FromResult(rules.GetValueOrDefault(kind));

    public Task<MaterialCategoryRule> SaveCategoryRuleAsync(MaterialCategoryRule rule, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (rules.Values.Any(item => item.PdmKind != rule.PdmKind && item.U9CategoryCode.Equals(rule.U9CategoryCode, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("U9C料品分类编码已映射到其他PLM分类。");
            rules[rule.PdmKind] = rule;
            if (categories.TryGetValue(rule.U9CategoryCode, out var category))
            {
                FreezeLegacySyncScope();
                categories[rule.U9CategoryCode] = category with
                {
                    Name = rule.U9CategoryName,
                    PdmKind = rule.PdmKind,
                    DefaultSupplyMode = rule.DefaultSupplyMode,
                    AllowCreate = rule.IsEnabled,
                    UpdatedBy = rule.UpdatedBy,
                    UpdatedAt = rule.UpdatedAt,
                    RowVersion = category.RowVersion + 1
                };
            }
            return Task.FromResult(rule);
        }
    }

    public Task<(PdmMaterial Material, MaterialSyncTask Task)> UpdateAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        MaterialSyncTask task,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (existing.ApprovalStatus != MaterialApprovalStatus.Approved && task.Operation != MaterialSyncOperation.SetAvailability
                || existing.SyncStatus == MaterialSyncStatus.Pending
                || existing.IsArchived && task.Operation != MaterialSyncOperation.SetAvailability && !(task.Operation == MaterialSyncOperation.Update && material.U9ReconciledAt.HasValue)
                || tasks.Values.Any(item => item.MaterialId == material.Id && item.Status == MaterialSyncStatus.Pending))
                throw new PdmRuleException("料品不是可变更状态，请刷新后重试。");
            if (tasks.Values.Any(item => item.MaterialId == task.MaterialId && item.Operation == task.Operation && item.PayloadSha256 == task.PayloadSha256))
                throw new PdmConflictException("相同内容的U9C同步任务已经存在。");
            if (task.Operation == MaterialSyncOperation.Create)
                task = task with { MaterialCodeApplicationId = tasks.Values.Where(item => item.MaterialId == material.Id
                        && item.Operation == MaterialSyncOperation.Create && item.Status is not (MaterialSyncStatus.Succeeded or MaterialSyncStatus.Superseded))
                    .MaxBy(item => item.CreatedAt)?.MaterialCodeApplicationId };
            foreach (var obsolete in tasks.Values.Where(item => item.MaterialId == material.Id && item.Status != MaterialSyncStatus.Succeeded).ToArray())
            {
                tasks[obsolete.Id] = obsolete with
                {
                    Status = MaterialSyncStatus.Superseded,
                    NextAttemptAt = null,
                    LastError = "料品已编辑，旧请求已废止。",
                    UpdatedAt = audit.OccurredAt
                };
            }
            var saved = material with
            {
                MaterialCode = existing.MaterialCode,
                ApprovalStatus = existing.ApprovalStatus,
                ApprovedBy = existing.ApprovedBy,
                ApprovedAt = existing.ApprovedAt,
                U9CategoryCode = material.CategoryCode,
                U9ItemId = existing.U9ItemId,
                U9ItemCode = existing.U9ItemCode,
                SyncStatus = task.Status,
                RowVersion = existing.RowVersion + 1
            };
            materials[saved.Id] = saved;
            tasks[task.Id] = task;
            return Task.FromResult((saved, task));
        }
    }

    public Task<PdmMaterial> ArchiveMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset archivedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(materialId, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (existing.IsArchived) throw new PdmRuleException("料品已经归档。");
            var archived = existing with
            {
                IsArchived = true,
                ArchivedBy = actor,
                ArchivedAt = archivedAt,
                UpdatedBy = actor,
                UpdatedAt = archivedAt,
                RowVersion = existing.RowVersion + 1
            };
            materials[materialId] = archived;
            return Task.FromResult(archived);
        }
    }

    public Task<PdmMaterial> ReactivateMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset reactivatedAt, CancellationToken cancellationToken, bool u9StateConfirmed = false)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(materialId, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (!existing.IsArchived) throw new PdmRuleException("料品当前已启用。");
            var reactivated = existing with
            {
                IsArchived = false,
                ArchivedBy = null,
                ArchivedAt = null,
                LastU9SyncedAt = u9StateConfirmed ? reactivatedAt : existing.LastU9SyncedAt,
                UpdatedBy = actor,
                UpdatedAt = reactivatedAt,
                RowVersion = existing.RowVersion + 1
            };
            materials[materialId] = reactivated;
            return Task.FromResult(reactivated);
        }
    }

    public Task<IReadOnlyList<string>> ListUnobservedU9CodesAsync(string categoryCode, DateTimeOffset synchronizedSince, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>(materials.Values.Where(item => (item.U9SyncConfirmed || item.SourceSystem == MaterialDataSource.U9C)
            && item.CategoryCode == categoryCode && (item.LastU9SyncedAt is null || item.LastU9SyncedAt < synchronizedSince)).Select(item=>item.MaterialCode).ToArray());

    public Task<PdmMaterial> DeleteLocalMaterialAsync(Guid materialId, long expectedRowVersion, bool u9AbsenceConfirmed, CancellationToken cancellationToken)
    {
        lock ((projectRepository as InMemoryPdmRepository)?.HeaderRemovalGate ?? gate)
        lock (gate)
        {
            if (!u9AbsenceConfirmed) throw new PdmRuleException("尚未实时确认U9C不存在，不能删除料品。");
            if (!materials.TryGetValue(materialId, out var existing)) throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (existing.SourceSystem != MaterialDataSource.Pdm || existing.MasterOwner != MaterialMasterOwner.Pdm)
                throw new PdmRuleException("只有PLM来源且PLM主控的料品可以删除。");
            if (CountMaterialReferencesAsync(materialId, cancellationToken).Result > 0)
                throw new PdmRuleException("料品已被BOM引用或来源于BOM，不能删除；可改为停用。");
            if (tasks.Values.Any(task => task.MaterialId == materialId && task.Status == MaterialSyncStatus.Pending))
                throw new PdmRuleException("U9C同步请求正在执行，结果确认前不能删除。");
            foreach (var task in tasks.Values.Where(task => task.MaterialId == materialId).ToArray()) tasks.TryRemove(task.Id, out _);
            materials.TryRemove(materialId, out _);
            return Task.FromResult(existing);
        }
    }

    public Task<(PdmMaterial Material, MaterialSyncTask Task)> ApproveAndEnqueueAsync(PdmMaterial material, long expectedRowVersion, string u9CategoryCode, MaterialSyncTask task, AuditEntry audit, CancellationToken cancellationToken, string? confirmedBrand = null)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var current)) throw new PdmNotFoundException("物料主档不存在。");
            if (current.RowVersion != expectedRowVersion) throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (current.ApprovalStatus != MaterialApprovalStatus.Draft) throw new PdmRuleException("物料主档已经批准。");
            if (materials.Values.Any(existing => existing.Id != material.Id
                && existing.MaterialCode.Equals(material.MaterialCode, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("PLM物料编码已存在。");
            if (tasks.Values.Any(existing => existing.MaterialId == task.MaterialId && existing.Operation == task.Operation && existing.PayloadSha256 == task.PayloadSha256))
                throw new PdmConflictException("相同内容的U9C同步任务已经存在。");
            var approved = material with
            {
                ApprovalStatus = MaterialApprovalStatus.Approved,
                ApprovedBy = audit.Actor,
                ApprovedAt = audit.OccurredAt,
                U9CategoryCode = u9CategoryCode,
                SyncStatus = MaterialSyncStatus.PreviewReady,
                UpdatedBy = audit.Actor,
                UpdatedAt = audit.OccurredAt,
                RowVersion = current.RowVersion + 1
            };
            if (confirmedBrand is not null) brandRepository?.ConfirmApproved(confirmedBrand);
            materials[material.Id] = approved;
            tasks[task.Id] = task;
            return Task.FromResult((approved, task));
        }
    }

    public Task<IReadOnlyList<MaterialSyncTask>> ListSyncTasksAsync(CancellationToken cancellationToken, bool includeCompletedBy = false) =>
        Task.FromResult<IReadOnlyList<MaterialSyncTask>>(tasks.Values.OrderByDescending(task => task.CreatedAt).Select(EnrichTask).ToArray());

    public Task<MaterialSyncTask?> FindSyncTaskAsync(Guid taskId, CancellationToken cancellationToken) =>
        Task.FromResult(tasks.TryGetValue(taskId, out var task) ? EnrichTask(task) : null);

    private MaterialSyncTask EnrichTask(MaterialSyncTask task)
    {
        var material = materials.GetValueOrDefault(task.MaterialId);
        var application = applications.Values
            .Where(item => item.MaterialId == task.MaterialId)
            .OrderByDescending(item => item.RequestedAt)
            .FirstOrDefault();
        return task with
        {
            MaterialCode = material?.MaterialCode,
            MaterialKind = material?.Kind,
            MaterialName = material?.Name,
            Specification = material?.Specification,
            Brand = material?.Brand,
            Remark = material?.Remark,
            CategoryCode = material?.CategoryCode,
            ProjectId = application?.ProjectId,
            ProjectCode = application?.ProjectCode,
            ProjectName = application?.ProjectName,
            BomHeaderKind = application?.BomHeaderKind,
            RequestedBy = application?.RequestedBy ?? material?.CreatedBy,
            RequestedAt = application?.RequestedAt ?? material?.CreatedAt
        };
    }

    public Task<MaterialSyncTask> RetrySyncTaskAsync(
        Guid taskId,
        string payloadJson,
        string payloadSha256,
        DateTimeOffset retriedAt,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!tasks.TryGetValue(taskId, out var task)) throw new PdmNotFoundException("U9C同步任务不存在。");
            if (task.Status is not (MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
                throw new PdmRuleException(task.Status == MaterialSyncStatus.Superseded
                    ? "料品已编辑，旧同步任务已废止，请使用最新请求。"
                    : "当前状态的同步任务不能重试。");
            var retried = task with
            {
                Status = MaterialSyncStatus.PreviewReady,
                PayloadJson = payloadJson,
                PayloadSha256 = payloadSha256,
                NextAttemptAt = null,
                LastError = null,
                ResponsePreview = null,
                UpdatedAt = retriedAt
            };
            tasks[taskId] = retried;
            return Task.FromResult(retried);
        }
    }

    public Task<MaterialSyncTask> ScheduleSyncTaskAsync(Guid taskId, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!tasks.TryGetValue(taskId, out var task)) throw new PdmNotFoundException("U9C同步任务不存在。");
            if (task.Status != MaterialSyncStatus.PreviewReady)
                throw new PdmRuleException("只有待执行的U9C同步任务才能进入后台队列。");
            var scheduled = task with { NextAttemptAt = dueAt, UpdatedAt = dueAt };
            tasks[taskId] = scheduled;
            return Task.FromResult(EnrichTask(scheduled));
        }
    }

    private readonly HashSet<Guid> automaticSyncBatches = [];

    public Task<MaterialSyncBatch> CreateSyncBatchAsync(MaterialSyncBatch batch, CancellationToken cancellationToken,
        Guid? bomHeaderApplicationId = null, bool automatic = false)
    {
        lock (gate)
        {
            var taskIds = batch.Items.Select(item => item.TaskId).ToHashSet();
            if (taskIds.Count != batch.Items.Count || taskIds.Any(taskId => !tasks.ContainsKey(taskId)))
                throw new PdmRuleException("部分U9C同步任务不存在，请刷新后重试。");
            if (taskIds.Select(taskId => tasks[taskId]).Any(task =>
                    task.Status is not (MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview)))
                throw new PdmRuleException("选中的任务状态已经变化，请刷新后重新选择待执行项。");
            var duplicate = syncBatches.Values
                .Where(value => value.Status is MaterialSyncBatchStatus.Queued or MaterialSyncBatchStatus.Running)
                .SelectMany(value => value.Items)
                .Any(item => taskIds.Contains(item.TaskId)
                    && item.Status is MaterialSyncBatchItemStatus.Queued or MaterialSyncBatchItemStatus.Running);
            if (duplicate) throw new PdmConflictException("选中的任务已存在于运行中的批次，请刷新后查看进度。");
            if (!syncBatches.TryAdd(batch.Id, batch)) throw new PdmConflictException("U9C批量同步批次已经存在。");
            if (bomHeaderApplicationId is Guid applicationId) bomHeaderSyncApplications.Add(batch.Id, applicationId);
            else if (automatic) automaticSyncBatches.Add(batch.Id);
            return Task.FromResult(batch);
        }
    }

    public Task<MaterialSyncBatch?> FindSyncBatchAsync(Guid batchId, CancellationToken cancellationToken) =>
        Task.FromResult(syncBatches.TryGetValue(batchId, out var batch) ? batch : null);

    public Task<IReadOnlyList<MaterialSyncBatch>> ListRecentSyncBatchesAsync(string actor, int limit, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialSyncBatch>>(syncBatches.Values
            .Where(batch => string.Equals(batch.RequestedBy, actor, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(batch => batch.CreatedAt)
            .Take(Math.Clamp(limit, 1, 50))
            .ToArray());

    public Task<IReadOnlyList<MaterialSyncBatchItem>> ListSyncBatchItemsForTaskAsync(Guid taskId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaterialSyncBatchItem>>(syncBatches.Values.SelectMany(batch => batch.Items)
            .Where(item => item.TaskId == taskId).ToArray());

    public Task<MaterialSyncBatchClaim?> ClaimNextSyncBatchItemAsync(
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            var candidate = syncBatches.Values
                .Where(batch => batch.Status is MaterialSyncBatchStatus.Queued or MaterialSyncBatchStatus.Running)
                .OrderBy(batch => batch.CreatedAt)
                .SelectMany(batch => batch.Items
                    .Where(item => item.Status == MaterialSyncBatchItemStatus.Queued
                        || item.Status == MaterialSyncBatchItemStatus.Running && item.LeaseExpiresAt <= now)
                    .OrderBy(item => item.Ordinal)
                    .Select(item => (Batch: batch, Item: item)))
                .FirstOrDefault();
            if (candidate.Batch is null) return Task.FromResult<MaterialSyncBatchClaim?>(null);

            var claimedItem = candidate.Item with
            {
                Status = MaterialSyncBatchItemStatus.Running,
                Message = null,
                StartedAt = candidate.Item.StartedAt ?? now,
                CompletedAt = null,
                LeaseExpiresAt = leaseExpiresAt
            };
            var items = candidate.Batch.Items.Select(item => item.Id == claimedItem.Id ? claimedItem : item).ToArray();
            var materialCode = tasks.TryGetValue(claimedItem.TaskId, out var task) ? task.MaterialCode : null;
            var updatedBatch = candidate.Batch with
            {
                Status = MaterialSyncBatchStatus.Running,
                StartedAt = candidate.Batch.StartedAt ?? now,
                CurrentTaskId = claimedItem.TaskId,
                CurrentMaterialCode = materialCode,
                LastError = null,
                Items = items
            };
            syncBatches[updatedBatch.Id] = updatedBatch;
            return Task.FromResult<MaterialSyncBatchClaim?>(new(updatedBatch, claimedItem,
                bomHeaderSyncApplications.TryGetValue(updatedBatch.Id, out var applicationId) ? applicationId : null,
                automaticSyncBatches.Contains(updatedBatch.Id), candidate.Item.Status == MaterialSyncBatchItemStatus.Running));
        }
    }

    public Task<MaterialSyncBatch> CompleteSyncBatchItemAsync(
        Guid batchId,
        Guid itemId,
        MaterialSyncBatchItemStatus status,
        string? message,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        if (status is not (MaterialSyncBatchItemStatus.Succeeded or MaterialSyncBatchItemStatus.Waiting or MaterialSyncBatchItemStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(status));
        lock (gate)
        {
            if (!syncBatches.TryGetValue(batchId, out var batch)) throw new PdmNotFoundException("U9C批量同步任务不存在。");
            var current = batch.Items.FirstOrDefault(item => item.Id == itemId)
                ?? throw new PdmNotFoundException("U9C批量同步明细不存在。");
            if (current.Status != MaterialSyncBatchItemStatus.Running)
                throw new PdmConflictException("U9C批量同步明细状态已变化。");
            var completedItem = current with
            {
                Status = status,
                Message = message,
                CompletedAt = completedAt,
                LeaseExpiresAt = null
            };
            var items = batch.Items.Select(item => item.Id == itemId ? completedItem : item).ToArray();
            var completedCount = items.Count(item => item.Status is MaterialSyncBatchItemStatus.Succeeded or MaterialSyncBatchItemStatus.Waiting or MaterialSyncBatchItemStatus.Failed);
            var succeededCount = items.Count(item => item.Status == MaterialSyncBatchItemStatus.Succeeded);
            var waitingCount = items.Count(item => item.Status == MaterialSyncBatchItemStatus.Waiting);
            var failedCount = items.Count(item => item.Status == MaterialSyncBatchItemStatus.Failed);
            var isComplete = completedCount == items.Length;
            var batchStatus = !isComplete ? MaterialSyncBatchStatus.Running
                : failedCount == items.Length ? MaterialSyncBatchStatus.Failed
                : failedCount > 0 || waitingCount > 0 ? MaterialSyncBatchStatus.PartiallySucceeded
                : MaterialSyncBatchStatus.Succeeded;
            var updated = batch with
            {
                Status = batchStatus,
                CompletedCount = completedCount,
                SucceededCount = succeededCount,
                WaitingCount = waitingCount,
                FailedCount = failedCount,
                CurrentTaskId = null,
                CurrentMaterialCode = null,
                LastError = status == MaterialSyncBatchItemStatus.Failed ? message : batch.LastError,
                CompletedAt = isComplete ? completedAt : null,
                Items = items
            };
            syncBatches[batchId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<(PdmMaterial Material, MaterialSyncTask Task)> ReassignMaterialCodeAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        string previousMaterialCode,
        MaterialSyncTask previousTask,
        MaterialSyncTask replacementTask,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!materials.TryGetValue(material.Id, out var current)) throw new PdmNotFoundException("料品主档不存在。");
            if (current.RowVersion != expectedRowVersion
                || !string.Equals(current.MaterialCode, previousMaterialCode, StringComparison.OrdinalIgnoreCase)
                || current.U9SyncConfirmed)
                throw new PdmConflictException("料品状态或料号已经变化，不能自动换号。");
            if (materials.Values.Any(item => item.Id != material.Id
                    && string.Equals(item.MaterialCode, material.MaterialCode, StringComparison.OrdinalIgnoreCase)))
                throw new PdmConflictException("重新分配的PLM料号已经被占用，请重试。");
            if (!tasks.TryGetValue(previousTask.Id, out var storedTask)
                || storedTask.Status is not (MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
                throw new PdmConflictException("原U9C同步任务状态已经变化，不能自动换号。");

            materials[material.Id] = material;
            tasks[previousTask.Id] = storedTask with
            {
                Status = MaterialSyncStatus.Superseded,
                NextAttemptAt = null,
                LastError = $"U9C已占用料号 {previousMaterialCode}，已自动换号。",
                UpdatedAt = audit.OccurredAt
            };
            tasks[replacementTask.Id] = replacementTask;
            foreach (var application in applications.Values.Where(item => item.MaterialId == material.Id).ToArray())
                applications[application.Id] = application with { MaterialCode = material.MaterialCode, RowVersion = application.RowVersion + 1 };
            return Task.FromResult((material, EnrichTask(replacementTask)));
        }
    }

    public Task<MaterialSyncTask> BeginSyncTaskAsync(Guid taskId, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!tasks.TryGetValue(taskId, out var task)) throw new PdmNotFoundException("U9C同步任务不存在。");
            if (task.Status is not (MaterialSyncStatus.PreviewReady or MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
                throw new PdmRuleException(task.Status switch
                {
                    MaterialSyncStatus.Succeeded => "已成功的同步任务不能重复执行。",
                    MaterialSyncStatus.Superseded => "料品已编辑，旧同步任务已废止，请使用最新请求。",
                    _ => "U9C同步任务正在执行。"
                });
            var started = task with
            {
                Status = MaterialSyncStatus.Pending,
                AttemptCount = task.AttemptCount + 1,
                NextAttemptAt = null,
                LastError = null,
                UpdatedAt = startedAt
            };
            tasks[taskId] = started;
            if (!materials.TryGetValue(task.MaterialId, out var material)) throw new PdmNotFoundException("同步任务对应的物料主档不存在。");
            materials[material.Id] = material with { SyncStatus = MaterialSyncStatus.Pending };
            return Task.FromResult(started);
        }
    }

    public Task<(PdmMaterial Material, MaterialSyncTask Task)> CompleteSyncTaskAsync(
        Guid taskId,
        string? u9ItemId,
        string u9ItemCode,
        string responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!tasks.TryGetValue(taskId, out var task)) throw new PdmNotFoundException("U9C同步任务不存在。");
            if (task.Status != MaterialSyncStatus.Pending) throw new PdmRuleException("只有执行中的U9C同步任务才能完成。");
            if (!materials.TryGetValue(task.MaterialId, out var material)) throw new PdmNotFoundException("同步任务对应的物料主档不存在。");
            var completedTask = task with
            {
                Status = MaterialSyncStatus.Succeeded,
                LastError = null,
                ResponsePreview = responsePreview,
                U9ItemId = u9ItemId,
                U9ItemCode = u9ItemCode,
                CompletedBy = audit.Actor,
                UpdatedAt = audit.OccurredAt
            };
            var completedMaterial = material with
            {
                U9ItemId = u9ItemId,
                U9ItemCode = u9ItemCode,
                SyncStatus = MaterialSyncStatus.Succeeded,
                U9SyncConfirmed = true,
                LastU9SyncedAt = audit.OccurredAt,
                U9IsEffective = task.Operation == MaterialSyncOperation.SetAvailability ? U9MaterialIntegrationService.AvailabilityState(task) : material.U9IsEffective,
                UpdatedBy = audit.Actor,
                UpdatedAt = audit.OccurredAt,
                RowVersion = material.RowVersion + 1
            };
            tasks[taskId] = completedTask;
            materials[material.Id] = completedMaterial;
            return Task.FromResult((completedMaterial, completedTask));
        }
    }

    public Task<MaterialSyncTask> FailSyncTaskAsync(
        Guid taskId,
        MaterialSyncStatus status,
        string error,
        string? responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        if (status is not (MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
            throw new ArgumentOutOfRangeException(nameof(status));
        lock (gate)
        {
            if (!tasks.TryGetValue(taskId, out var task)) throw new PdmNotFoundException("U9C同步任务不存在。");
            if (task.Status is not (MaterialSyncStatus.Pending or MaterialSyncStatus.PreviewReady))
                throw new PdmRuleException("只有待执行或执行中的U9C同步任务才能记录失败。");
            if (!materials.TryGetValue(task.MaterialId, out var material)) throw new PdmNotFoundException("同步任务对应的物料主档不存在。");
            var failed = task with
            {
                Status = status,
                LastError = error,
                ResponsePreview = responsePreview,
                UpdatedAt = audit.OccurredAt
            };
            tasks[taskId] = failed;
            materials[material.Id] = material with
            {
                SyncStatus = status,
                UpdatedBy = audit.Actor,
                UpdatedAt = audit.OccurredAt,
                RowVersion = material.RowVersion + 1
            };
            return Task.FromResult(failed);
        }
    }

    public Task<U9MaterialIntegrationConfiguration> GetIntegrationConfigurationAsync(CancellationToken cancellationToken) => Task.FromResult(configuration);

    public Task<U9MaterialFullSyncRun?> GetLatestU9MaterialFullSyncRunAsync(CancellationToken cancellationToken)
    {
        lock (gate) return Task.FromResult(latestFullSyncRun);
    }

    public Task<U9MaterialFullSyncRun> SaveU9MaterialFullSyncRunAsync(U9MaterialFullSyncRun run, CancellationToken cancellationToken,
        IReadOnlyList<U9MissingCheck>? missing = null)
    {
        lock (gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (missing is { Count: > 0 } && run.Status == U9MaterialFullSyncStatus.Succeeded && run.SkippedCount == 0)
            {
                var counts = missing.ToDictionary(m => m.Category, m =>
                    RecordMissingU9MaterialsAsync(m.Category, m.Since, "", run.CompletedAt!.Value, default, m.Codes).Result);
                run = run with { CategoryResults = run.CategoryResults.Select(c => c with
                    { ConflictCount = c.ConflictCount + counts.GetValueOrDefault(c.CategoryCode) }).ToArray() };
            }
            latestFullSyncRun = run;
            if (run.CompletedAt is not null && (latestCompletedFullSyncRun is null || run.StartedAt >= latestCompletedFullSyncRun.StartedAt))
                latestCompletedFullSyncRun = run;
            return Task.FromResult(run);
        }
    }

    public Task<U9MaterialIntegrationConfiguration> SaveIntegrationConfigurationAsync(U9MaterialIntegrationConfiguration value, CancellationToken cancellationToken)
    {
        configuration = value;
        return Task.FromResult(configuration);
    }

    private PdmMaterial WithCounts(PdmMaterial material) => WithCounts(material,
        attachments.Values.Where(value => value.MaterialId == material.Id).ToArray(), bomLinks.Values.Count(value => value == material.Id));

    private static PdmMaterial WithCounts(PdmMaterial material, IEnumerable<MaterialAttachment> files, int linkedBomItems) => material with
    {
        ReferenceCount = (material.SourceBomItemId is null ? 0 : 1) + linkedBomItems,
        Model3DAttachmentCount = files.Count(value => value.Kind == MaterialAttachmentKind.Model3D),
        DocumentAttachmentCount = files.Count(value => value.Kind == MaterialAttachmentKind.Document && !value.IsRemoved),
        Drawing2DAttachmentCount = files.Count(value => value.Kind == MaterialAttachmentKind.Drawing2D),
        EnabledDrawing2DVersion = files.FirstOrDefault(value => value.Kind == MaterialAttachmentKind.Drawing2D && value.IsEnabled)?.VersionNumber,
        EnabledModel3DVersion = files.FirstOrDefault(value => value.Kind == MaterialAttachmentKind.Model3D && value.IsEnabled)?.VersionNumber
    };

    private static MaterialCategory Category(string code, string name, string? parentCode, MaterialKind? kind, bool allowCreate, DateTimeOffset now, int sortOrder) =>
        new(code, name, parentCode, null, kind, kind is MaterialKind.NonStandard or MaterialKind.Product ? MaterialSupplyMode.Manufacture : MaterialSupplyMode.Purchase,
            allowCreate, true, true, code, 7, code, sortOrder, "system", now, 1);

    private static long MaximumSequence(int sequenceLength) =>
        checked((long)Math.Pow(10, sequenceLength) - 1);

    private MaterialCategory WithCurrentSequence(MaterialCategory category)
    {
        lock (gate)
        {
            return category with { CurrentSequence = materialCodeCounters.GetValueOrDefault(category.CounterScope) };
        }
    }
}
