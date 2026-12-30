using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed class InMemoryMaterialBrandRepository : IMaterialBrandRepository
{
    private readonly Dictionary<Guid, MaterialBrand> values = new();
    public Task<IReadOnlyList<MaterialBrand>> ListAsync(CancellationToken ct) { lock (values) return Task.FromResult<IReadOnlyList<MaterialBrand>>(values.Values.OrderBy(brand => brand.Name).ToArray()); }
    public Task<MaterialBrand?> FindAsync(string name, CancellationToken ct)
    {
        lock (values) return Task.FromResult(values.Values.FirstOrDefault(brand =>
            brand.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase) || brand.PreviousNames.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase)));
    }

    internal void ConfirmApproved(string name)
    {
        lock (values)
        {
            var existing = values.Values.FirstOrDefault(brand => brand.PreviousNames.Append(brand.Name).Contains(name, StringComparer.OrdinalIgnoreCase));
            if (existing is null)
            {
                var id = Guid.NewGuid();
                values[id] = new(id, name, true, 1, []);
            }
            else if (!existing.IsActive || !string.Equals(existing.Name, name, StringComparison.Ordinal))
                throw new PdmConflictException("品牌名称或启用状态已变更，请刷新后重新核对料品。");
        }
    }

    public Task<MaterialBrand> SaveAsync(MaterialBrand brand, long? expectedVersion, CancellationToken ct)
    {
        lock (values)
        {
            var current = values.GetValueOrDefault(brand.Id);
            if (current is not null && current.RowVersion != expectedVersion) throw new PdmConflictException("品牌已被其他人员修改，请刷新后重试。");
            if (values.Values.Any(other => other.Id != brand.Id && other.PreviousNames.Append(other.Name).Contains(brand.Name, StringComparer.OrdinalIgnoreCase)))
                throw new PdmConflictException("该品牌已由其他人员维护，请刷新后选择。");
            var saved = brand with { RowVersion = (current?.RowVersion ?? 0) + 1 };
            values[brand.Id] = saved;
            return Task.FromResult(saved);
        }
    }
}

public sealed class MySqlMaterialBrandRepository(IOptions<PdmDatabaseOptions> options) : IMaterialBrandRepository
{
    private const string BrandSelect = """
        SELECT b.id Id,b.name Name,b.is_active IsActive,b.row_version RowVersion,b.previous_names PreviousNames
        FROM material_brand b
        """;

    public async Task<IReadOnlyList<MaterialBrand>> ListAsync(CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        using var grid = await connection.QueryMultipleAsync(new CommandDefinition(BrandSelect + """
             WHERE NOT EXISTS(SELECT 1 FROM material_brand_alias k
                 WHERE k.alias_key=UPPER(TRIM(b.name)) COLLATE utf8mb4_0900_bin AND k.brand_id<>b.id)
             ORDER BY b.name;
            SELECT brand_id BrandId,alias_name Name FROM material_brand_alias
            """, cancellationToken: ct));
        var rows = (await grid.ReadAsync<BrandRow>()).ToArray();
        var aliases = (await grid.ReadAsync<AliasRow>()).ToLookup(row => row.BrandId, row => row.Name);
        return rows.Select(row => Map(row, aliases[row.Id])).ToArray();
    }

    public async Task<MaterialBrand?> FindAsync(string name, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var row = await connection.QuerySingleOrDefaultAsync<BrandRow>(new CommandDefinition(BrandSelect + """
             WHERE b.id=COALESCE(
                (SELECT k.brand_id FROM material_brand_alias k WHERE k.alias_key=UPPER(TRIM(@name)) COLLATE utf8mb4_0900_bin),
                (SELECT direct.id FROM material_brand direct WHERE direct.name=@name AND BINARY UPPER(TRIM(direct.name))=BINARY UPPER(TRIM(@name))))
            """, new { name = name.Trim() }, cancellationToken: ct));
        return row is null ? null : Map(row, []);
    }

    internal static async Task ConfirmApprovedAsync(MySqlConnection connection, MySqlTransaction transaction, string name, CancellationToken ct)
    {
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO material_brand(id,name,is_active,previous_names,row_version)
            SELECT @Id,@name,1,JSON_ARRAY(),1 FROM DUAL
            WHERE NOT EXISTS(SELECT 1 FROM material_brand_alias WHERE alias_key=UPPER(TRIM(@name)) COLLATE utf8mb4_0900_bin)
            ON DUPLICATE KEY UPDATE id=material_brand.id
            """, new { Id = Guid.NewGuid(), name }, transaction, cancellationToken: ct));
        var confirmed = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition("""
            SELECT b.name FROM material_brand b
            WHERE b.is_active=1 AND b.id=COALESCE(
                (SELECT brand_id FROM material_brand_alias WHERE alias_key=UPPER(TRIM(@name)) COLLATE utf8mb4_0900_bin),
                (SELECT id FROM material_brand WHERE name=@name AND BINARY UPPER(TRIM(name))=BINARY UPPER(TRIM(@name))))
            FOR UPDATE
            """, new { name }, transaction, cancellationToken: ct));
        if (!string.Equals(confirmed, name, StringComparison.Ordinal))
            throw new PdmConflictException("品牌名称或启用状态已变更，请刷新后重新核对料品。");
    }
    public async Task<MaterialBrand> SaveAsync(MaterialBrand brand, long? expectedVersion, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var parameters = new { brand.Id, brand.Name, brand.IsActive, PreviousNames = JsonSerializer.Serialize(brand.PreviousNames), ExpectedVersion = expectedVersion };
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        try
        {
            var changed = await connection.ExecuteAsync(new CommandDefinition(expectedVersion.HasValue
                ? "UPDATE material_brand SET name=@Name,is_active=@IsActive,previous_names=@PreviousNames,row_version=row_version+1 WHERE id=@Id AND row_version=@ExpectedVersion"
                : "INSERT INTO material_brand(id,name,is_active,previous_names,row_version) VALUES(@Id,@Name,@IsActive,@PreviousNames,1)", parameters, transaction, cancellationToken: ct));
            if (changed == 0) throw new PdmConflictException("品牌已被其他人员修改，请刷新后重试。");
            foreach (var alias in brand.PreviousNames.Append(brand.Name).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO material_brand_alias(alias_key,alias_name,brand_id) VALUES(UPPER(TRIM(@alias)),@alias,@Id)
                    ON DUPLICATE KEY UPDATE alias_key=material_brand_alias.alias_key
                    """, new { alias, brand.Id }, transaction, cancellationToken: ct));
                var owner = await connection.QuerySingleAsync<Guid>(new CommandDefinition("""
                    SELECT brand_id FROM material_brand_alias WHERE alias_key=UPPER(TRIM(@alias)) COLLATE utf8mb4_0900_bin FOR UPDATE
                    """, new { alias }, transaction, cancellationToken: ct));
                if (owner != brand.Id) throw new PdmConflictException("品牌名称或曾用名称已被其他品牌使用。");
            }
            await transaction.CommitAsync(ct);
        }
        catch (MySqlException error) when (error.Number == 1062) { throw new PdmConflictException("品牌名称已存在，请选择已有品牌。"); }
        return brand with { RowVersion = (expectedVersion ?? 0) + 1 };
    }
    private static MaterialBrand Map(BrandRow row, IEnumerable<string> aliases) => new(row.Id, row.Name, row.IsActive, row.RowVersion,
        (JsonSerializer.Deserialize<string[]>(row.PreviousNames) ?? []).Concat(aliases)
            .Where(alias => !string.Equals(alias, row.Name, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToArray());
    private sealed record BrandRow(Guid Id, string Name, bool IsActive, long RowVersion, string PreviousNames);
    private sealed record AliasRow(Guid BrandId, string Name);
}
