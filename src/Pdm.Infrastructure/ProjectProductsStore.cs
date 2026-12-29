using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private static string ProductCatalogKey(Guid company) => $"project_products_{company:N}";

    public async Task<ProductCatalog> ReadProductCatalogAsync(Guid companyId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        return await ProductCatalogAsync(db, null, companyId, ct);
    }

    private async Task<ProductCatalog> ProductCatalogAsync(MySqlConnection db, MySqlTransaction? transaction, Guid companyId, CancellationToken ct)
    {
        var parameters = new { Key = ProductCatalogKey(companyId) };
        if (transaction is not null)
            await db.ExecuteAsync(new CommandDefinition("""
                INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES(@Key,@Value,UTC_TIMESTAMP(6))
                ON DUPLICATE KEY UPDATE setting_key=@Key
                """, new { parameters.Key, Value = JsonSerializer.Serialize(ProductCatalog.Empty, jsonOptions) }, transaction, cancellationToken: ct));
        const string sql = "SELECT setting_value FROM pdm_system_setting WHERE setting_key=@Key";
        var value = await db.ExecuteScalarAsync<string>(new CommandDefinition(sql + (transaction is null ? "" : " FOR UPDATE"),
            parameters, transaction, cancellationToken: ct));
        return value is null ? ProductCatalog.Empty : JsonSerializer.Deserialize<ProductCatalog>(value, jsonOptions)!;
    }

    private async Task SaveProductCatalogAsync(MySqlConnection db, MySqlTransaction transaction, Guid companyId, ProductCatalog catalog, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(catalog, jsonOptions);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 16_777_215)
            throw new PdmRuleException("产品分类和标签过多，请联系管理员。");
        await db.ExecuteAsync(new CommandDefinition("""
            UPDATE pdm_system_setting SET setting_value=@Value,updated_at=UTC_TIMESTAMP(6) WHERE setting_key=@Key
            """, new { Key = ProductCatalogKey(companyId), Value = json }, transaction, cancellationToken: ct));
    }

    public async Task<ProductCatalog> SaveCategoriesAsync(Guid companyId, SaveProductCategories change, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        await using var transaction = await db.BeginTransactionAsync(ct);
        var current = await ProductCatalogAsync(db, transaction, companyId, ct);
        var updated = current.ChangeCategories(change);
        await SaveProductCatalogAsync(db, transaction, companyId, updated, ct);
        await transaction.CommitAsync(ct);
        return updated;
    }

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectProduct>>> ReadProjectProductsAsync(IReadOnlyCollection<Project> roots, CancellationToken ct)
    {
        var result = new Dictionary<Guid, IReadOnlyList<ProjectProduct>>();
        if (roots.Count == 0) return result;
        await using var db = await OpenAsync(ct);
        var rows = await db.QueryAsync<(Guid ProjectId, Guid CompanyId, string ApprovedId, string Products)>(new CommandDefinition("""
            SELECT p.id, p.organization_id, JSON_UNQUOTE(JSON_EXTRACT(a.payload_json,'$.projectId')), JSON_EXTRACT(a.payload_json,'$.data.input.products')
            FROM project p JOIN project_application a ON a.id=p.source_application_id AND a.company_id=p.organization_id
            WHERE p.id IN @Ids AND p.parent_project_id IS NULL AND a.status IN @Approved
                AND JSON_TYPE(JSON_EXTRACT(a.payload_json,'$.data.input.products'))='ARRAY'
            """, new { Ids = roots.Select(p => p.Id).ToArray(),
                Approved = new[] { ProjectApplicationService.Approved, ProjectApplicationService.PendingContract } }, cancellationToken: ct));
        foreach (var group in rows.GroupBy(row => row.CompanyId))
        {
            var categories = ProjectProducts.CategoryIndex(await ProductCatalogAsync(db, null, group.Key, ct));
            foreach (var row in group)
            {
                if (!Guid.TryParse(row.ApprovedId, out var approved) || row.ProjectId != approved) continue;
                var products = JsonSerializer.Deserialize<ProjectProduct[]>(row.Products, jsonOptions);
                if (products is { Length: > 0 }) result[row.ProjectId] = ProjectProducts.Display(products, categories);
            }
        }
        return result;
    }
}

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<Guid, ProductCatalog> productCatalogs = [];
    public Task<ProductCatalog> ReadProductCatalogAsync(Guid companyId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(productCatalogs.GetValueOrDefault(companyId) ?? ProductCatalog.Empty);
    }

    public Task<ProductCatalog> SaveCategoriesAsync(Guid companyId, SaveProductCategories change, CancellationToken ct)
    {
        lock (gate)
        {
            var current = productCatalogs.GetValueOrDefault(companyId) ?? ProductCatalog.Empty;
            return Task.FromResult(productCatalogs[companyId] = current.ChangeCategories(change));
        }
    }

    public Task<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectProduct>>> ReadProjectProductsAsync(IReadOnlyCollection<Project> roots, CancellationToken ct)
    {
        lock (gate)
        {
            var result = new Dictionary<Guid, IReadOnlyList<ProjectProduct>>();
            foreach (var group in roots.GroupBy(p => p.OrganizationId))
            {
                if (group.Key is not Guid company) continue;
                var categories = ProjectProducts.CategoryIndex(productCatalogs.GetValueOrDefault(company) ?? ProductCatalog.Empty);
                foreach (var root in group)
                    if (root.ParentProjectId is null && root.SourceApplicationId is Guid id &&
                        projectApplications.TryGetValue(id, out var app) && app.CompanyId == company && app.ProjectId == root.Id &&
                        app.HasApprovedProject() && app.Data.Input.Products is { Count: > 0 } rows)
                        result[root.Id] = ProjectProducts.Display(rows, categories);
            }
            return Task.FromResult<IReadOnlyDictionary<Guid, IReadOnlyList<ProjectProduct>>>(result);
        }
    }
}
