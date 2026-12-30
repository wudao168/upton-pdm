using System.Text.Json;
using Dapper;
using MySqlConnector;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlMaterialRepository
{
    private static async Task<string[]> ReadEquivalentBrandNamesAsync(MySqlConnection connection, string? brand, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(brand)) return [];
        var key = brand.Trim().ToUpperInvariant();
        var names = await connection.QueryAsync<string>(new CommandDefinition("""
            SELECT a.alias_key FROM material_brand_alias a
            WHERE a.brand_id=(SELECT brand_id FROM material_brand_alias
                WHERE alias_key=CONVERT(@key USING utf8mb4) COLLATE utf8mb4_0900_bin)
            """, new { key }, cancellationToken: ct));
        return names.Append(key).Distinct(StringComparer.Ordinal).ToArray();
    }

    private static async Task<Dictionary<string, string>> ReadBrandAliasesForSearchAsync(MySqlConnection connection, string[] terms, CancellationToken ct)
    {
        terms = terms.Where(term => term.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length == 0) return [];
        var rows = (await connection.QueryAsync<KeywordBrandAlias>(new CommandDefinition("""
            SELECT a.brand_id BrandId,a.alias_key AliasKey,a.alias_name AliasName,b.name CanonicalName
            FROM material_brand_alias a JOIN material_brand b ON b.id=a.brand_id
            JOIN (
                SELECT DISTINCT matched.brand_id FROM material_brand_alias matched
                JOIN JSON_TABLE(@terms,'$[*]' COLUMNS(term VARCHAR(128) PATH '$')) keyword
                  ON LOCATE(keyword.term COLLATE utf8mb4_0900_as_ci, matched.alias_name COLLATE utf8mb4_0900_as_ci)>0
            ) hits ON hits.brand_id=a.brand_id
            """, new { terms = JsonSerializer.Serialize(terms) }, cancellationToken: ct))).ToArray();
        var searchable = rows.GroupBy(row => row.BrandId).ToDictionary(group => group.Key, group =>
            string.Join(" ", group.Select(row => row.AliasName).Append(group.First().CanonicalName).Distinct(StringComparer.OrdinalIgnoreCase)));
        return rows.ToDictionary(row => row.AliasKey, row => searchable[row.BrandId], StringComparer.Ordinal);
    }

    private sealed record KeywordBrandAlias(Guid BrandId, string AliasKey, string AliasName, string CanonicalName);
}
