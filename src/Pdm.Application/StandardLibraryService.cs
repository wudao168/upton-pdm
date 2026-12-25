using System.Text.RegularExpressions;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed class StandardLibraryService(
    IStandardLibraryRepository standardLibrary,
    IMaterialRepository materials,
    IPdmRepository repository,
    TimeProvider timeProvider,
    IEngineeringKitRepository? kits = null,
    IStockedMaterialStore? stockedMaterials = null,
    StockedMaterialGate? stockedGate = null, IMaterialRelationRepository? relations = null, PurchaseCostService? purchaseCosts = null)
{
    private static readonly Regex CategoryIconKeyPattern = new(@"\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public async Task<IReadOnlyList<StandardLibraryCategory>> ListCategoriesAsync(
        bool includeInactive, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, includeInactive ? PermissionCodes.StandardLibraryManage : PermissionCodes.StandardLibraryView, cancellationToken);
        var categories = await standardLibrary.ListCategoriesAsync(true, cancellationToken);
        var hidden = NavigationHiddenIds(categories);
        return categories.Where(category => includeInactive || category.IsActive)
            .Select(category => hidden.Contains(category.Id) ? category with { IsHiddenInNavigation = true } : category)
            .ToArray();
    }

    private static HashSet<Guid> NavigationHiddenIds(IReadOnlyList<StandardLibraryCategory> categories)
    {
        var hidden = categories.Where(category => category.IsHidden).Select(category => category.Id).ToHashSet();
        if (hidden.Count == 0) return hidden;

        var children = categories.ToLookup(category => category.ParentId);
        var remaining = new Queue<Guid>(hidden);
        while (remaining.TryDequeue(out var id))
            foreach (var child in children[id])
                if (hidden.Add(child.Id)) remaining.Enqueue(child.Id);
        return hidden;
    }

    public async Task<StandardLibraryCategory> SaveCategoryAsync(
        Guid? categoryId,
        SaveStandardLibraryCategoryCommand command,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        var name = command.Name?.Trim() ?? string.Empty;
        if (name.Length is < 1 or > 150) throw new PdmRuleException("标准分类名称必须为1至150个字符。");
        var iconKey = string.IsNullOrWhiteSpace(command.IconKey) ? null : command.IconKey.Trim();
        if (iconKey is not null && (iconKey.Length > 40 || !CategoryIconKeyPattern.IsMatch(iconKey)))
            throw new PdmRuleException("标准分类图标样式无效，请重新选择。");
        var all = await standardLibrary.ListCategoriesAsync(true, cancellationToken);
        var current = all.FirstOrDefault(item => item.Id == categoryId);
        if ((current is not null && StandardLibraryDefaults.IsUncategorized(current))
            || all.Any(item => item.Id == command.ParentId && StandardLibraryDefaults.IsUncategorized(item)))
            throw new PdmRuleException("未分类是系统保留分类，不能修改、停用或添加子分类。");
        if (command.ParentId is not null && all.All(item => item.Id != command.ParentId)) throw new PdmNotFoundException("上级标准分类不存在。");
        if (categoryId is not null && command.ParentId == categoryId) throw new PdmRuleException("标准分类不能将自己设为上级。");
        if (all.Any(item => item.Id != categoryId && item.ParentId == command.ParentId && string.Equals(item.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)))
            throw new PdmConflictException("同一上级下已存在同名标准分类。");
        ValidateHierarchy(all, categoryId, command.ParentId);

        var now = timeProvider.GetUtcNow();
        StandardLibraryCategory saved;
        if (categoryId is null)
        {
            saved = await standardLibrary.CreateCategoryAsync(new(
                Guid.NewGuid(), name, command.ParentId, command.SortOrder, command.IsActive,
                actor, now, actor, now, 1)
            {
                IconKey = iconKey,
                IsHidden = command.IsHidden ?? false
            }, cancellationToken);
        }
        else
        {
            if (command.ExpectedRowVersion is null) throw new PdmRuleException("修改标准分类必须提供数据版本。");
            var existing = current ?? throw new PdmNotFoundException("标准分类不存在。");
            saved = await standardLibrary.UpdateCategoryAsync(existing with
            {
                Name = name,
                IconKey = command.IconKey is null ? existing.IconKey : iconKey,
                ParentId = command.ParentId,
                SortOrder = command.SortOrder,
                IsActive = command.IsActive,
                IsHidden = command.IsHidden ?? existing.IsHidden,
                UpdatedBy = actor,
                UpdatedAt = now
            }, command.ExpectedRowVersion.Value, cancellationToken);
        }
        var visibilityChanged = current is not null && current.IsHidden != saved.IsHidden;
        var summary = visibilityChanged ? $"{(saved.IsHidden ? "隐藏" : "恢复显示")}标准分类：{saved.Name}" : $"标准分类：{saved.Name}";
        await AuditAsync(actor, categoryId is null ? "standard-library.category.create" : "standard-library.category.update", saved.Id, summary, cancellationToken);
        return saved;
    }

    public async Task ReorderCategoriesAsync(Guid? parentId, IReadOnlyList<StandardLibraryCategoryOrder>? order,
        string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        if (order is null || order.Count < 2 || order.Any(item => item.Id == Guid.Empty || item.RowVersion < 1)
            || order.Select(item => item.Id).Distinct().Count() != order.Count)
            throw new PdmRuleException("分类顺序无效，请刷新后重试。");

        var count = await standardLibrary.ReorderCategoriesAsync(parentId, order, actor, timeProvider.GetUtcNow(), cancellationToken);
        if (count > 0)
            await AuditAsync(actor, "standard-library.category.reorder", parentId ?? order[0].Id, $"调整同级标准分类顺序，更新 {count} 项", cancellationToken);
    }

    public async Task DeleteCategoryAsync(Guid categoryId, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        if (stockedGate is not null) await stockedGate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            var category = await standardLibrary.FindCategoryAsync(categoryId, cancellationToken);
            if (category is not null && StandardLibraryDefaults.IsUncategorized(category)) throw new PdmRuleException("未分类是系统保留分类，不能删除。");
            if (stockedMaterials is not null)
                foreach (var scope in await stockedMaterials.ListScopesAsync(cancellationToken))
                    if ((await stockedMaterials.ReadAsync(scope, cancellationToken)).Memberships.Any(item => item.CategoryId == categoryId))
                        throw new PdmRuleException("该分类已收录常备件，请先移除收录关系后再删除分类。");
            await standardLibrary.DeleteCategoryAsync(categoryId, expectedRowVersion, cancellationToken);
            await AuditAsync(actor, "standard-library.category.delete", categoryId, "删除空标准分类", cancellationToken);
        }
        finally { stockedGate?.Semaphore.Release(); }
    }

    public async Task<StandardLibraryMaterialPage> ListMaterialsAsync(
        StandardLibraryQuery query,
        string actor,
        UserRole role,
        CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryView, cancellationToken);
        var search = MaterialKeywordSearch.Parse(query.Query);
        var categories = await standardLibrary.ListCategoriesAsync(true, cancellationToken);
        var memberships = await standardLibrary.ListMembershipsAsync(cancellationToken);
        var scope = query.CategoryId is null ? null : DescendantIds(categories, query.CategoryId.Value);
        var scopedGroups = memberships.Where(item => scope is null || scope.Contains(item.CategoryId)).GroupBy(item => item.MaterialId).ToArray();
        var membershipByMaterial = memberships.ToLookup(item => item.MaterialId);
        var categoryById = categories.ToDictionary(item => item.Id);
        var rows = new List<(StandardLibraryMaterial Row, int Rank)>();
        MaterialRelationTemplate PublishedRelation(MaterialRelationTemplate template)
        {
            var mains = template.PublishedMainMaterials.Select(main => main with { StandardLibraryCategories = membershipByMaterial[main.MaterialId]
                .Select(link => categoryById.GetValueOrDefault(link.CategoryId)).OfType<StandardLibraryCategory>()
                .Where(category => category.IsActive && !StandardLibraryDefaults.IsUncategorized(category)).ToArray() }).ToArray();
            return template with { DraftRevision = null, PublishedRevision = template.PublishedRevision! with { MainMaterials = mains },
                StandardLibraryCategories = mains.SelectMany(main => main.StandardLibraryCategories).DistinctBy(category => category.Id).ToArray() };
        }
        var publishedRelations = relations is null ? new Dictionary<Guid, MaterialRelationTemplate>()
            : (await relations.ListTemplatesAsync(false, cancellationToken)).Where(item => !item.IsArchived && item.PublishedRevision is not null)
                .Select(PublishedRelation).SelectMany(item => item.PublishedMainMaterials.Select(main => (main.MaterialId, Template: item))).ToDictionary(item => item.MaterialId, item => item.Template);
        var scopedMaterials = (await materials.FindMaterialsByIdsAsync(scopedGroups.Select(group => group.Key).ToArray(), cancellationToken))
            .ToDictionary(material => material.Id);
        foreach (var group in scopedGroups)
        {
            var material = scopedMaterials.GetValueOrDefault(group.Key);
            if (material is null || (!query.IncludeInactive && material.IsArchived) || material.ApprovalStatus != MaterialApprovalStatus.Approved || !material.U9SyncConfirmed) continue;
            if (query.RecommendedOnly && !material.IsRecommended) continue;
            if (!string.IsNullOrWhiteSpace(query.Brand) && !string.Equals(material.Brand?.Trim(), query.Brand.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
            var rank = search.Rank(material);
            if (rank == MaterialKeywordSearch.NoMatch) continue;
            var rowCategories = group.Select(item => categoryById.GetValueOrDefault(item.CategoryId)).Where(item => item is not null).Cast<StandardLibraryCategory>()
                .OrderBy(item => item.SortOrder).ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase).ToArray();
            rows.Add((new(material, rowCategories, null, Relation: publishedRelations.GetValueOrDefault(material.Id)), rank));
        }

        if (kits is not null)
        {
            foreach (var kit in await kits.ListAsync(true, cancellationToken))
            {
                if (!query.IncludeInactive && !kit.IsActive) continue;
                if (query.RecommendedOnly && !kit.IsRecommended) continue;
                if (scope is not null && (kit.StandardLibraryCategoryId is not Guid categoryId || !scope.Contains(categoryId))) continue;
                if (!string.IsNullOrWhiteSpace(query.Brand) && !string.Equals(kit.Brand.Trim(), query.Brand.Trim(), StringComparison.OrdinalIgnoreCase)) continue;
                var rank = search.Rank(kit.Code, kit.Name, kit.Model, kit.Brand);
                if (rank == MaterialKeywordSearch.NoMatch) continue;
                // 仅用于统一列表的字段投影；套件及其组成仍由套件仓储管理。
                var material = new PdmMaterial(kit.Id, kit.Code!, kit.Name, MaterialKind.Standard, MaterialSupplyMode.Purchase, "001",
                    kit.Model, null, kit.Description, kit.Brand, null, null, null, null, MaterialApprovalStatus.Approved,
                    null, null, null, null, null, MaterialSyncStatus.NotQueued, kit.CreatedBy, kit.CreatedAt, kit.UpdatedBy, kit.UpdatedAt,
                    kit.RowVersion, ReferenceCount: kit.ReferenceCount, IsRecommended: kit.IsRecommended, SelectionAdvice: kit.SelectionAdvice,
                    ReferencePrice: kit.ReferencePrice, CoverImageAttachmentId: kit.CoverImageAttachmentId)
                { Model3DAttachmentCount = kit.Model3DAttachmentCount, DocumentAttachmentCount = kit.DocumentAttachmentCount };
                var kitCategories = kit.StandardLibraryCategoryId is Guid id && categoryById.TryGetValue(id, out var category)
                    ? new[] { category } : Array.Empty<StandardLibraryCategory>();
                rows.Add((new(material, kitCategories, null, kit with { Revisions = kit.Revisions.Where(item => item.State == EngineeringKitRevisionState.Released).ToArray() }, Relation: publishedRelations.GetValueOrDefault(kit.Id)), rank));
            }
        }

        var ordered = rows.OrderByDescending(item => item.Rank)
            .ThenByDescending(item => item.Row.Material.IsRecommended)
            .ThenByDescending(item => item.Row.Material.ReferenceCount)
            .ThenBy(item => item.Row.Material.MaterialCode, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Row.Material.Id)
            .Select(item => item.Row)
            .ToArray();
        var page = Math.Max(1, query.Page);
        var pageSize = Math.Clamp(query.PageSize, 1, 100);
        var pageRows = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToArray();
        PurchaseCostRows? costs = null;
        var canViewCost = purchaseCosts is not null && TenantContext.CompanyId.HasValue
            && await repository.HasUserPermissionAsync(actor, role, PurchaseCostPermissions.StandardView, cancellationToken);
        if (canViewCost)
            costs = await purchaseCosts!.ReadRowsAsync(TenantContext.CompanyId!.Value,
                pageRows.Where(row => row.Kit is null).Select(row => row.Material.MaterialCode).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(), cancellationToken);
        var materialCoverIds = pageRows.Where(row => row.Kit is null).Select(row => row.Material.CoverImageAttachmentId).OfType<Guid>().ToArray();
        var kitCoverIds = pageRows.Where(row => row.Kit is not null).Select(row => row.Material.CoverImageAttachmentId).OfType<Guid>().ToArray();
        var materialCovers = (await materials.FindMaterialAttachmentsByIdsAsync(materialCoverIds, cancellationToken)).ToDictionary(item => item.Id);
        var kitCovers = kits is null ? null : (await kits.FindLibraryAttachmentsByIdsAsync(kitCoverIds, cancellationToken)).ToDictionary(item => item.Id);
        var notes = await standardLibrary.ListMaterialNotesAsync(pageRows.Where(row => row.Kit is null).Select(row => row.Material.Id).ToArray(), cancellationToken);
        return new StandardLibraryMaterialPage(pageRows.Select(row => row with
            {
                LibraryRemark = notes.GetValueOrDefault(row.Material.Id),
                PurchaseCost = row.Kit is null ? costs?.For(row.Material.MaterialCode, row.Material.UnitCode, showSource: true) : null
            })
            .Select(row => row.Material.CoverImageAttachmentId is Guid id
            ? row with { CoverImage = row.Kit is null ? materialCovers.GetValueOrDefault(id) : kitCovers?.GetValueOrDefault(id) }
            : row).ToArray(), ordered.Length, page, pageSize) { CanViewPurchaseCost = canViewCost };
    }

    public async Task AddMaterialsAsync(AddStandardLibraryMaterialsCommand command, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        var categoryIds = command.CategoryIds.Distinct().ToArray();
        var materialIds = command.MaterialIds.Distinct().ToArray();
        if (categoryIds.Length == 0 || materialIds.Length == 0) throw new PdmRuleException("请选择标准分类和料品。");
        var categories = await standardLibrary.ListCategoriesAsync(false, cancellationToken);
        if (categoryIds.Any(id => categories.All(item => item.Id != id))) throw new PdmRuleException("只能加入已启用的标准分类。");
        foreach (var materialId in materialIds)
        {
            var material = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("待加入料品不存在。");
            if (material.IsArchived || material.ApprovalStatus != MaterialApprovalStatus.Approved || !material.U9SyncConfirmed)
                throw new PdmRuleException($"料品 {material.MaterialCode} 尚未满足“未停用、已批准、U9C已确认”的入库条件。");
        }
        var now = timeProvider.GetUtcNow();
        await standardLibrary.AddMembershipsAsync(
            (from categoryId in categoryIds from materialId in materialIds select new StandardLibraryMembership(categoryId, materialId, actor, now)).ToArray(),
            cancellationToken);
        await AuditAsync(actor, "standard-library.membership.add", Guid.Empty, $"加入 {materialIds.Length} 个料品到 {categoryIds.Length} 个标准分类", cancellationToken);
    }

    public async Task RemoveMaterialAsync(Guid categoryId, Guid materialId, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        if (stockedGate is not null) await stockedGate.Semaphore.WaitAsync(cancellationToken);
        try
        {
            if (stockedMaterials is not null && !(await standardLibrary.ListMembershipsAsync(cancellationToken))
                    .Any(item => item.MaterialId == materialId && item.CategoryId != categoryId))
                foreach (var scope in await stockedMaterials.ListScopesAsync(cancellationToken))
                    if ((await stockedMaterials.ReadAsync(scope, cancellationToken)) is { } catalog
                        && catalog.Memberships.Any(item => item.MaterialId == materialId)
                        && catalog.Snapshots.Any(item => item.MaterialId == materialId && item.IsFormal))
                        throw new PdmRuleException("该料品仍是常备件，必须保留至少一条标准库收录关系；请先从常备件移除后再操作。");
            await standardLibrary.RemoveMembershipAsync(categoryId, materialId, cancellationToken);
            await AuditAsync(actor, "standard-library.membership.remove", materialId, $"从标准分类 {categoryId} 移出料品", cancellationToken);
        }
        finally { stockedGate?.Semaphore.Release(); }
    }

    public async Task<PdmMaterial> SetRecommendedAsync(Guid materialId, bool isRecommended, long expectedRowVersion, string actor, UserRole role, CancellationToken cancellationToken)
    {
        await RequireAsync(actor, role, PermissionCodes.StandardLibraryManage, cancellationToken);
        var material = await materials.FindMaterialAsync(materialId, cancellationToken) ?? throw new PdmNotFoundException("料品主档不存在。");
        if (material.IsArchived) throw new PdmRuleException("已停用料品不能设置推荐属性。");
        var saved = await materials.UpdatePlmMetadataAsync(material with { IsRecommended = isRecommended, UpdatedBy = actor, UpdatedAt = timeProvider.GetUtcNow() }, expectedRowVersion, cancellationToken);
        await AuditAsync(actor, "standard-library.material.recommend", materialId, isRecommended ? "设为推荐料品" : "取消推荐料品", cancellationToken);
        return saved;
    }

    private static void ValidateHierarchy(IReadOnlyList<StandardLibraryCategory> categories, Guid? categoryId, Guid? parentId)
    {
        var byId = categories.ToDictionary(item => item.Id);
        var visited = new HashSet<Guid>();
        var current = parentId;
        var depth = 1;
        while (current is not null)
        {
            if (!visited.Add(current.Value) || current == categoryId) throw new PdmRuleException("标准分类层级不能形成循环。");
            depth++;
            if (depth > 10) throw new PdmRuleException("标准分类最多支持10级。");
            current = byId.GetValueOrDefault(current.Value)?.ParentId;
        }
        if (categoryId is not null)
        {
            var descendants = categories.Where(item => item.ParentId is not null).GroupBy(item => item.ParentId!.Value).ToDictionary(group => group.Key, group => group.Select(item => item.Id).ToArray());
            var subtreeDepth = SubtreeDepth(categoryId.Value, descendants, new HashSet<Guid>());
            if (depth + subtreeDepth - 1 > 10) throw new PdmRuleException("标准分类最多支持10级。");
        }
    }

    private static int SubtreeDepth(Guid id, IReadOnlyDictionary<Guid, Guid[]> children, HashSet<Guid> path)
    {
        if (!path.Add(id)) throw new PdmRuleException("标准分类层级不能形成循环。");
        var depth = children.GetValueOrDefault(id)?.Select(child => SubtreeDepth(child, children, path)).DefaultIfEmpty(0).Max() ?? 0;
        path.Remove(id);
        return depth + 1;
    }

    private static HashSet<Guid> DescendantIds(IReadOnlyList<StandardLibraryCategory> categories, Guid root)
    {
        var result = new HashSet<Guid> { root };
        var changed = true;
        while (changed)
        {
            changed = false;
            foreach (var category in categories.Where(item => item.ParentId is not null && result.Contains(item.ParentId.Value)))
                changed |= result.Add(category.Id);
        }
        return result;
    }

    private async Task RequireAsync(string actor, UserRole role, string permission, CancellationToken cancellationToken)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, permission, cancellationToken)) throw new UnauthorizedAccessException("当前角色无权执行此操作。");
    }

    private Task AuditAsync(string actor, string action, Guid id, string summary, CancellationToken cancellationToken) =>
        repository.AppendAuditAsync(new AuditEntry(Guid.NewGuid(), timeProvider.GetUtcNow(), actor, action, nameof(StandardLibraryCategory), id.ToString(), summary), cancellationToken);
}
