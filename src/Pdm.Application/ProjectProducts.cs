using Upton.Pdm.Domain;

namespace Upton.Pdm.Application;

public sealed record ProjectProduct(string Name, string Model, Guid? CategoryId, IReadOnlyList<string> Tags,
    Guid Id = default, string CategoryName = "")
{
    // Calculated from the current company catalog, never stored in an application snapshot.
    [System.Text.Json.Serialization.JsonIgnore]
    public int? CategoryOrder { get; init; }
}
public sealed record ProductCategory(Guid Id, string Name, bool Enabled);
public sealed record SaveProductCategories(long Revision, IReadOnlyList<ProductCategory> Categories);
public sealed record ProductCatalog(long Revision, IReadOnlyList<ProductCategory> Categories, IReadOnlyList<string> Tags)
{
    public static readonly ProductCatalog Empty = new(0, [], []);
    public ProductCatalog ForEditor(bool canApply) => canApply ? this : this with { Tags = [] };

    public ProductCatalog ChangeCategories(SaveProductCategories change)
    {
        if (Revision != change.Revision) throw new PdmConflictException("产品分类已更新，请刷新后重新编辑。");
        if (change.Categories is null || change.Categories.Count > 1000)
            throw new PdmRuleException("产品分类最多 1000 项。");
        var remaining = Categories.Select(item => item.Id).ToHashSet();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var categories = new List<ProductCategory>();
        foreach (var item in change.Categories)
        {
            if (item is null || string.IsNullOrWhiteSpace(item.Name) || item.Name.Trim().Length > 50)
                throw new PdmRuleException("请填写产品分类名称，最多 50 字。");
            if (!names.Add(item.Name.Trim())) throw new PdmRuleException("产品分类名称不能重复。");
            if (item.Id != Guid.Empty && !remaining.Remove(item.Id))
                throw new PdmRuleException("产品分类重复或不属于当前公司。");
            categories.Add(item with { Id = item.Id == Guid.Empty ? Guid.NewGuid() : item.Id, Name = item.Name.Trim() });
        }
        if (remaining.Count != 0) throw new PdmRuleException("已有分类可停用，不能删除。");
        return this with { Revision = Revision + 1, Categories = categories };
    }

    // Called under the same write lock as the application. A failed save never adds suggestions.
    public ProductCatalog Prepare(ref ProjectApplication application, ref ProjectApplicationEvent entry, ProjectApplication? previous)
    {
        var rows = application.Data.Input.Products;
        if (rows is not { Count: > 0 }) return this;
        if (rows.Count > 200) throw new PdmRuleException("每份申请最多填写 200 个产品。");
        var existing = (previous?.Data.Input.Products ?? []).ToDictionary(row => row.Id);
        var categories = Categories.ToDictionary(category => category.Id);
        var tags = Tags.ToDictionary(tag => tag, StringComparer.OrdinalIgnoreCase);
        var products = new List<ProjectProduct>(rows.Count);
        var ids = new HashSet<Guid>();
        foreach (var row in rows)
        {
            if (row is null || row.Name?.Trim().Length > 100 || row.Model?.Trim().Length > 100)
                throw new PdmRuleException($"第 {products.Count + 1} 行产品信息无效，名称和型号各不超过 100 字。");
            var id = row.Id == Guid.Empty ? Guid.NewGuid() : row.Id;
            if (!ids.Add(id)) throw new PdmRuleException("产品记录重复，请重新添加。");
            var categoryName = "";
            if (row.CategoryId is Guid categoryId)
            {
                if (!categories.TryGetValue(categoryId, out var category) ||
                    (!category.Enabled && existing.GetValueOrDefault(id)?.CategoryId != categoryId))
                    throw new PdmRuleException($"第 {products.Count + 1} 行产品分类已停用或不可用，请重新选择。");
                categoryName = category.Name;
            }
            if (row.Tags?.Count > 30) throw new PdmRuleException("每个产品最多选择 30 个标签。");
            var selected = new List<string>();
            foreach (var value in row.Tags ?? [])
            {
                var tag = value?.Trim();
                if (string.IsNullOrEmpty(tag)) continue;
                if (tag.Length > 40) throw new PdmRuleException("每个产品标签最多 40 字。");
                tags.TryAdd(tag, tag);
                if (!selected.Contains(tags[tag])) selected.Add(tags[tag]);
            }
            products.Add(new(row.Name?.Trim() ?? "", row.Model?.Trim() ?? "", row.CategoryId, selected, id, categoryName));
        }
        var data = application.Data with { Input = application.Data.Input with { Products = products } };
        application = application with { Data = data };
        entry = entry with { Data = data };
        return tags.Count == Tags.Count ? this : this with { Tags = tags.Values.ToArray() };
    }
}

public sealed partial class ProjectApplicationService
{
    public async Task<ProductCatalog> SaveProductCategoriesAsync(SaveProductCategories input, string actor, UserRole role, CancellationToken ct)
    {
        if (!await repository.HasUserPermissionAsync(actor, role, PermissionCodes.ProductCategoryManage, ct))
            throw new UnauthorizedAccessException("当前账号没有维护产品分类的权限。");
        var updated = await applications.SaveCategoriesAsync(await Company(ct), input, ct);
        return updated.ForEditor(await CanApply(actor, role, ct));
    }
}

public static class ProjectProducts
{
    public static void RequireComplete(IReadOnlyList<ProjectProduct>? rows)
    {
        if (rows is not { Count: > 0 }) throw new PdmRuleException("请在售前资料中至少填写一个产品。");
        for (var index = 0; index < rows.Count; index++)
        {
            var row = rows[index];
            if (row is null || string.IsNullOrWhiteSpace(row.Name))
                throw new PdmRuleException($"请填写第 {index + 1} 行的产品名称。");
            if (row.CategoryId is not Guid id || id == Guid.Empty)
                throw new PdmRuleException($"请选择第 {index + 1} 行的产品分类。");
            if (row.Tags is null || !row.Tags.Any(tag => !string.IsNullOrWhiteSpace(tag)))
                throw new PdmRuleException($"请为第 {index + 1} 行产品至少添加一个标签。");
        }
    }

    public static IReadOnlyDictionary<Guid, (string Name, int Order)> CategoryIndex(ProductCatalog catalog) =>
        catalog.Categories.Select((category, order) => (category, order))
            .ToDictionary(item => item.category.Id, item => (item.category.Name, item.order));

    public static IReadOnlyList<ProjectProduct> Display(IReadOnlyList<ProjectProduct> rows,
        IReadOnlyDictionary<Guid, (string Name, int Order)> categories) =>
        rows.Select(row => row.CategoryId is Guid id && categories.TryGetValue(id, out var category)
            ? row with { CategoryName = category.Name, CategoryOrder = category.Order } : row).ToArray();

    public static async Task<IReadOnlyList<Project>> WithFiltersAsync(IReadOnlyList<Project> projects,
        IProjectApplicationRepository applications, CancellationToken ct)
    {
        var roots = projects.Where(p => p.ParentProjectId is null && p.CanReadContent &&
            p.SourceApplicationId.HasValue && p.OrganizationId.HasValue).ToArray();
        if (roots.Length == 0) return projects;
        var rows = await applications.ReadProjectProductsAsync(roots, ct);
        if (rows.Count == 0) return projects;
        return projects.Select(p => rows.TryGetValue(p.Id, out var products)
            ? p with { ProductFilters = products.Select(row => new ProjectProductFilterRow(row.CategoryId, row.CategoryName, row.Tags, row.CategoryOrder, row.Name)).ToArray() }
            : p).ToArray();
    }
}
