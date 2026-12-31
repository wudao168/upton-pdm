using System.Diagnostics;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlMaterialRepository : IMaterialRepository
{
    private const string BomHeaderMaterialLinksSql = """
        SELECT material_id AS MaterialId,project_id AS ProjectId,bom_kind AS Kind FROM project_bom_header
        UNION SELECT mother_material_id,project_id,bom_kind FROM bom_version WHERE mother_material_id IS NOT NULL AND bom_kind IN ('Standard','NonStandard','Electrical')
        UNION SELECT material_id,project_id,bom_header_kind FROM material_code_application WHERE material_id IS NOT NULL AND bom_item_id IS NULL AND bom_header_kind IS NOT NULL
        """;

    public async Task<IReadOnlyList<BomHeaderMaterialLink>> ListBomHeaderMaterialLinksAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return (await connection.QueryAsync<BomHeaderMaterialLink>(new CommandDefinition(BomHeaderMaterialLinksSql, cancellationToken: cancellationToken))).ToArray();
    }
    private readonly string connectionString;
    // MySQL keeps a derived table with LIMIT separate. This value includes every matching row.
    private const string UnboundedCandidateLimit = " LIMIT 18446744073709551615";
    private readonly ILogger<MySqlMaterialRepository>? logger;
    private static readonly JsonSerializerOptions jsonOptions = new(JsonSerializerDefaults.Web);

    public MySqlMaterialRepository(IOptions<PdmDatabaseOptions> options, ILogger<MySqlMaterialRepository>? logger = null)
    {
        connectionString = options.Value.ConnectionString;
        this.logger = logger;
        if (string.IsNullOrWhiteSpace(connectionString)) throw new InvalidOperationException("PLM MySQL连接字符串未配置。 ");
        DefaultTypeMap.MatchNamesWithUnderscores = true;
    }

    public async Task<IReadOnlyList<string>> ListMaterialBrandsAsync(string? query, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var term = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        var aliases = await ReadBrandAliasesForSearchAsync(connection, [term ?? string.Empty], cancellationToken);
        var brands = await connection.QueryAsync<string>(new CommandDefinition(
            """
            WITH source_brands AS (
                SELECT DISTINCT UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin AS brand_key
                FROM material_master WHERE is_archived=0 AND NULLIF(TRIM(brand),'') IS NOT NULL
                AND (@term IS NULL OR LOCATE(UPPER(@term),UPPER(TRIM(brand)))>0
                    OR UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @AliasNames)
            )
            SELECT DISTINCT COALESCE(b.name,s.brand_key) AS brand_name
            FROM source_brands s LEFT JOIN material_brand_alias a ON a.alias_key=s.brand_key
            LEFT JOIN material_brand b ON b.id=a.brand_id
            WHERE b.id IS NULL OR b.is_active=1 ORDER BY brand_name LIMIT 50
            """, new { term, AliasNames = aliases.Keys.ToArray() }, cancellationToken: cancellationToken));
        return brands.ToArray();
    }

    public async Task<IReadOnlyList<PdmMaterial>> ListMaterialsAsync(string? query, string? categoryCode, bool includeArchived, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : $"%{query.Trim()}%";
        var normalizedCategory = string.IsNullOrWhiteSpace(categoryCode) ? null : categoryCode.Trim();
        if (query?.Trim() is { Length: 11 } exactCode && exactCode.All(char.IsAsciiDigit))
        {
            var exact = (await connection.QueryAsync<MaterialRow>(new CommandDefinition(
                MaterialSelect + " WHERE material_code=@ExactCode AND (@IncludeArchived=1 OR is_archived=0)"
                    + " AND (@CategoryCode IS NULL OR category_code=@CategoryCode)",
                new { ExactCode = exactCode, IncludeArchived = includeArchived, CategoryCode = normalizedCategory },
                cancellationToken: cancellationToken))).ToArray();
            if (exact.Length > 0) return exact.Select(MapMaterial).ToArray();
        }
        var aliases = await ReadBrandAliasesForSearchAsync(connection, [query?.Trim() ?? string.Empty], cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect +
            " WHERE (@IncludeArchived=1 OR is_archived=0)" +
            " AND (@CategoryCode IS NULL OR category_code=@CategoryCode)" +
            " AND (@Query IS NULL OR material_code LIKE @Query OR name LIKE @Query OR specification LIKE @Query OR material LIKE @Query OR brand LIKE @Query OR UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @AliasNames OR purchase_link LIKE @Query)" +
            " ORDER BY is_recommended DESC,reference_count DESC,material_code LIMIT @Limit",
            new { Query = normalizedQuery, AliasNames = aliases.Keys.ToArray(), CategoryCode = normalizedCategory, IncludeArchived = includeArchived, Limit = Math.Clamp(limit, 1, 500) },
            cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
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
        using var timing = logger is null ? null : new MaterialPageTiming(logger);
        await using var connection = await OpenAsync(cancellationToken);
        timing?.Next("筛选准备");
        var normalizedCategory = string.IsNullOrWhiteSpace(categoryCode) ? null : $"{categoryCode.Trim()}%";
        var normalizedBrand = string.IsNullOrWhiteSpace(brand) ? null : brand.Trim();

        var normalizedPageSize = Math.Clamp(pageSize, 1, 200);
        var normalizedPage = Math.Max(page, 1);
        var exactCode = search.ExactMaterialCode ?? (search.IsEmpty ? fields?.ExactCode : null);
        var useNameIndex = fields is { Name: not null, Specification: null, ExactCode: null } && exactCode is null;
        var filters = includeArchived && picker is null ? " WHERE 1=1" : " WHERE is_archived=0";
        var materialTable = "material_master";
        if (normalizedCategory is not null) filters += " AND category_code LIKE @CategoryCode";
        var brandNames = await ReadEquivalentBrandNamesAsync(connection, normalizedBrand, cancellationToken);
        bool BrandMatches(string? value) => picker!.MatchesBrand(value, normalizedBrand)
            || value is not null && brandNames.Contains(value.Trim().ToUpperInvariant(), StringComparer.Ordinal);
        if (normalizedBrand is not null && picker is null) filters += " AND UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @BrandNames";
        var parameters = new DynamicParameters(new
        {
            CategoryCode = normalizedCategory,
            Brand = normalizedBrand,
            BrandNames = brandNames,
            Offset = (long)(normalizedPage - 1) * normalizedPageSize,
            PageSize = normalizedPageSize
        });
        if (fields?.Name is { } name)
        {
            parameters.Add("FilterName", name);
            const string nameMatch = "LOCATE(UPPER(CONVERT(@FilterName USING utf8mb4)) COLLATE utf8mb4_0900_as_ci, name_lookup COLLATE utf8mb4_0900_as_ci)>0";
            if (useNameIndex)
            {
                var archived = includeArchived && picker is null ? "" : " AND is_archived=0";
                materialTable = "(SELECT id AS matching_name_id FROM material_master FORCE INDEX(ix_material_name_lookup)"
                    + " WHERE " + nameMatch + archived + UnboundedCandidateLimit + ") matching_names"
                    + " STRAIGHT_JOIN material_master ON material_master.id=matching_names.matching_name_id";
            }
            else filters += " AND " + nameMatch;
        }
        if (fields?.Specification is { } specification)
        {
            parameters.Add("FilterSpecification", specification);
            filters += " AND specification_lookup=UPPER(@FilterSpecification)"
                + " AND CAST(specification_lookup AS BINARY)=CAST(UPPER(@FilterSpecification) AS BINARY)";
        }
        if (fields?.Code is { } code && (fields.ExactCode is null || fields.ExactCode != exactCode))
        {
            parameters.Add("FilterCode", code);
            filters += fields.ExactCode is not null ? " AND material_code=@FilterCode"
                : " AND LOCATE(CONVERT(@FilterCode USING utf8mb4) COLLATE utf8mb4_0900_as_ci, material_code COLLATE utf8mb4_0900_as_ci)>0";
        }
        var ordinaryFilters = ordinaryOnly ?
            " AND NOT EXISTS (SELECT 1 FROM project_bom_header h WHERE h.material_id=material_master.id)" +
            " AND NOT EXISTS (SELECT 1 FROM bom_version v WHERE v.mother_material_id=material_master.id AND v.bom_kind IN ('Standard','NonStandard','Electrical'))" +
            " AND NOT EXISTS (SELECT 1 FROM material_code_application a WHERE a.material_id=material_master.id AND a.bom_item_id IS NULL AND a.bom_header_kind IS NOT NULL)" : "";
        if (picker is not null)
        {
            filters += " AND approval_status='Approved'";
            if (picker.BomKind is { } kind)
            {
                parameters.Add("BomKind", kind.ToString());
                filters += " AND material_kind=@BomKind";
            }
            else filters += " AND u9_sync_confirmed=1";
        }
        // A complete official code uses the material_code index and has a single exact meaning.
        if (exactCode is not null)
        {
            parameters.Add("ExactCode", exactCode);
            timing?.Next("料号精确查询");
            var exact = await connection.QuerySingleOrDefaultAsync<MaterialRow>(new CommandDefinition(
                MaterialSelect + filters + ordinaryFilters + " AND material_code=@ExactCode", parameters, cancellationToken: cancellationToken));
            var exactBrands = picker is null ? null : MaterialPickerFilter.SortBrandOptions([exact?.DisplayBrand ?? exact?.Brand]);
            if (picker is not null && !BrandMatches(exact?.DisplayBrand ?? exact?.Brand)) exact = null;
            return new(normalizedPage == 1 && exact is not null ? [MapMaterial(exact)] : [],
                exact is null ? 0 : 1, normalizedPage, normalizedPageSize, exactBrands);
        }
        var searching = !search.IsEmpty;
        string[]? brands = null;
        if (!searching && picker is not null)
        {
            timing?.Next("可选品牌");
            var available = await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT DISTINCT TRIM(brand) FROM " + materialTable + filters + ordinaryFilters + " AND NULLIF(TRIM(brand),'') IS NOT NULL",
                parameters, cancellationToken: cancellationToken));
            brands = MaterialPickerFilter.SortBrandOptions(available);
            if (normalizedBrand is not null) filters += picker.BomKind.HasValue
                ? " AND (LOCATE(LOWER(@Brand),LOWER(brand))>0 OR UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @BrandNames)"
                : " AND UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @BrandNames";
        }
        var countWithPage = useNameIndex && !searching && picker is null;
        var total = 0;
        if (!searching && !countWithPage)
        {
            timing?.Next("统计匹配数");
            total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COUNT(*) FROM " + materialTable + filters + ordinaryFilters, parameters, cancellationToken: cancellationToken));
        }
        var effectiveSortBy = string.IsNullOrWhiteSpace(sortBy) ? (string.IsNullOrWhiteSpace(createdAtOrder) ? null : "createdAt") : sortBy;
        var effectiveSortOrder = string.IsNullOrWhiteSpace(sortOrder) ? createdAtOrder : sortOrder;
        var orderBy = (effectiveSortBy, effectiveSortOrder) switch
        {
            ("materialCode", "asc") => " ORDER BY material_code ASC,id",
            ("materialCode", "desc") => " ORDER BY material_code DESC,id",
            ("name", "asc") => " ORDER BY name ASC,material_code,id",
            ("name", "desc") => " ORDER BY name DESC,material_code,id",
            ("specification", "asc") => " ORDER BY specification ASC,material_code,id",
            ("specification", "desc") => " ORDER BY specification DESC,material_code,id",
            ("brand", "asc") => " ORDER BY brand ASC,material_code,id",
            ("brand", "desc") => " ORDER BY brand DESC,material_code,id",
            ("createdBy", "asc") => " ORDER BY created_by ASC,material_code,id",
            ("createdBy", "desc") => " ORDER BY created_by DESC,material_code,id",
            ("createdAt", "asc") => " ORDER BY created_at ASC,material_code,id",
            ("createdAt", "desc") => " ORDER BY created_at DESC,material_code,id",
            _ => " ORDER BY (approval_status='Draft' AND is_archived=0) DESC," +
            " CASE WHEN approval_status='Draft' AND is_archived=0 THEN created_at END DESC," +
            " is_recommended DESC,reference_count DESC,material_code"
        };
        // Sort only identifiers and ranking values; load attachment counts and wide fields for this page.
        var aliases = searching ? await ReadBrandAliasesForSearchAsync(connection,
            search.Terms.Select(term => term.Text).Append(search.Whole.Text).ToArray(), cancellationToken) : new Dictionary<string, string>();
        var useCoveringModelSearch = false;
        if (searching)
        {
            var candidates = MySqlMaterialKeywordSearch.BuildCandidatePredicates(search, parameters,
                "material_code", "name", "specification", "brand", aliases.Keys.ToArray());
            filters += " AND " + candidates.Filter;
            useCoveringModelSearch = candidates.HasDigitRun && ordinaryOnly && picker is null
                && normalizedCategory is null && normalizedBrand is null
                && fields is not { Name: not null } and not { Specification: not null } and not { Code: not null };
            if (useCoveringModelSearch)
            {
                var archive = includeArchived ? "1=1" : "is_archived=0";
                // The existing raw predicate above still verifies each candidate before ranking.
                if (candidates.UseDigitIndex)
                {
                    var idsWithDigits = $"""
                        SELECT id AS matching_keyword_id FROM material_master FORCE INDEX(ix_material_keyword_digits)
                        WHERE {archive} AND LOCATE(CAST(@KeywordCandidateDigits AS BINARY),keyword_digits)>0
                        """;
                    if (candidates.BrandAlias is not null)
                    {
                        idsWithDigits += $"""

                            UNION DISTINCT
                            SELECT /*+ INDEX(material_master ix_material_keyword_brand) */ id FROM material_master
                            WHERE {archive} AND {candidates.BrandAlias}
                            """;
                    }
                    materialTable = $"({idsWithDigits}{UnboundedCandidateLimit}) matching_keywords"
                        + " STRAIGHT_JOIN material_master ON material_master.id=matching_keywords.matching_keyword_id";
                }
                else materialTable = $"""
                    (SELECT id AS matching_keyword_id FROM material_master FORCE INDEX(ix_material_master_search)
                     WHERE {archive} AND {candidates.CodeOrName}
                     UNION DISTINCT
                     SELECT id FROM material_master FORCE INDEX(ix_material_specification_lookup)
                     WHERE {archive} AND (LOCATE(CAST(@KeywordCandidateDigits AS BINARY),CAST(specification_lookup AS BINARY))>0
                         OR OCTET_LENGTH(specification_lookup)<>CHAR_LENGTH(specification_lookup))
                     UNION DISTINCT
                     SELECT /*+ INDEX(material_master ix_material_keyword_brand) */ id FROM material_master
                     WHERE {archive} AND {candidates.Brand}) matching_keywords
                    STRAIGHT_JOIN material_master ON material_master.id=matching_keywords.matching_keyword_id
                    """;
            }
        }
        const string pageColumns = "material_master.id,material_code,name,specification,brand,created_by,created_at,approval_status,is_archived,is_recommended";
        if (searching && ordinaryOnly && !useNameIndex && !useCoveringModelSearch && fields?.Specification is null && fields?.ExactCode is null)
        {
            materialTable = "(SELECT " + pageColumns + ",source_bom_item_id FROM material_master" + filters
                + UnboundedCandidateLimit + ") material_master";
            filters = " WHERE 1=1";
        }
        filters += ordinaryFilters;
        const string referenceColumns = ",COALESCE(material_links.link_count,0) + CASE WHEN source_bom_item_id IS NULL THEN 0 ELSE 1 END AS reference_count";
        const string referenceJoin = " LEFT JOIN (SELECT material_id,COUNT(*) AS link_count FROM bom_material_link GROUP BY material_id) material_links" +
            " ON material_links.material_id=material_master.id";
        var needsReferences = effectiveSortBy is null;
        var referencesForCandidates = needsReferences && fields?.Specification is not null;
        const string candidateReferenceColumns = ",(SELECT COUNT(*) FROM bom_material_link link WHERE link.material_id=material_master.id)"
            + " + CASE WHEN source_bom_item_id IS NULL THEN 0 ELSE 1 END AS reference_count";
        var projection = searching ? "id,material_code,name,specification,brand"
            : countWithPage ? "id,COUNT(*) OVER() AS total" : "id";
        var candidateSql = !needsReferences ? "SELECT " + projection + " FROM " + materialTable + filters
            : "SELECT " + projection + " FROM (SELECT " + pageColumns + (referencesForCandidates ? candidateReferenceColumns : referenceColumns)
                + " FROM " + materialTable + (referencesForCandidates ? "" : referenceJoin) + filters + ") page_candidates";
        Guid[] ids;
        timing?.Next("读取候选");
        if (searching)
        {
            var candidates = await connection.QueryAsync<MaterialKeywordCandidate<Guid>>(new CommandDefinition(
                candidateSql + orderBy, parameters, cancellationToken: cancellationToken));
            timing?.Next("匹配排序");
            var matchedBrands = picker is null ? null : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            (ids, total) = MySqlMaterialKeywordSearch.Page(search, candidates, normalizedPage, normalizedPageSize, cancellationToken,
                picker is null ? null : brand =>
                {
                    if (!string.IsNullOrWhiteSpace(brand)) matchedBrands!.Add(brand.Trim());
                    return BrandMatches(brand);
                }, raw => raw is not null && aliases.TryGetValue(raw.Trim().ToUpperInvariant(), out var terms) ? terms : raw);
            if (matchedBrands is not null) brands = MaterialPickerFilter.SortBrandOptions(matchedBrands);
        }
        else
        {
            var pageQuery = new CommandDefinition(candidateSql + orderBy + " LIMIT @PageSize OFFSET @Offset",
                parameters, cancellationToken: cancellationToken);
            if (countWithPage)
            {
                var results = (await connection.QueryAsync<(Guid Id, int Total)>(pageQuery)).AsList();
                ids = results.Select(row => row.Id).ToArray();
                if (ids.Length > 0) total = results[0].Total;
                else if (normalizedPage > 1)
                {
                    timing?.Next("核对末页");
                    total = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                        "SELECT COUNT(*) FROM " + materialTable + filters, parameters, cancellationToken: cancellationToken));
                }
            }
            else ids = (await connection.QueryAsync<Guid>(pageQuery)).ToArray();
        }
        if (ids.Length == 0) return new([], total, normalizedPage, normalizedPageSize, brands);
        timing?.Next("读取当前页");
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE id IN @Ids", new { Ids = ids }, cancellationToken: cancellationToken));
        var byId = rows.ToDictionary(row => row.Id);
        return new(ids.Where(byId.ContainsKey).Select(id => MapMaterial(byId[id])).ToArray(), total, normalizedPage, normalizedPageSize, brands);
    }

    private sealed class MaterialPageTiming(ILogger logger) : IDisposable
    {
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private readonly List<(string Phase, long Milliseconds)> elapsed = [];
        private string phase = "等待数据库连接";
        private long phaseStart;

        public void Next(string name)
        {
            var now = clock.ElapsedMilliseconds;
            elapsed.Add((phase, now - phaseStart));
            phase = name;
            phaseStart = now;
        }

        public void Dispose()
        {
            if (clock.ElapsedMilliseconds < 500 && !logger.IsEnabled(LogLevel.Debug)) return;
            Next("");
            logger.Log(clock.ElapsedMilliseconds >= 500 ? LogLevel.Information : LogLevel.Debug,
                "料品主档查询耗时 {ElapsedMs} 毫秒，阶段 {Phases}", clock.ElapsedMilliseconds,
                string.Join("，", elapsed.Select(item => $"{item.Phase} {item.Milliseconds} 毫秒")));
        }
    }

    public async Task<IReadOnlyList<PdmMaterial>> ListPendingMasterMaterialsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE approval_status='Draft' AND is_archived=0 AND source_bom_item_id IS NULL" +
            " AND NOT EXISTS (SELECT 1 FROM material_code_application a WHERE a.material_id=material_master.id)" +
            " ORDER BY created_at DESC,material_code,id", cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<PdmMaterial?> FindMaterialAsync(Guid materialId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await FindMaterialAsync(connection, null, materialId, cancellationToken);
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindMaterialsByIdsAsync(IReadOnlyList<Guid> materialIds, CancellationToken cancellationToken)
    {
        if (materialIds.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        var result = new List<PdmMaterial>(materialIds.Count);
        foreach (var ids in materialIds.Distinct().Chunk(500))
        {
            var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
                MaterialSelect + " WHERE id IN @Ids", new { Ids = ids }, cancellationToken: cancellationToken));
            result.AddRange(rows.Select(MapMaterial));
        }
        return result;
    }

    public async Task<PdmMaterial?> FindMaterialByCodeAsync(string materialCode, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE material_code=@MaterialCode", new { MaterialCode = materialCode }, cancellationToken: cancellationToken));
        return row is null ? null : MapMaterial(row);
    }

    public async Task<IReadOnlyList<string>> FindUnconfirmedApplicationCodesAsync(IReadOnlyList<string> codes, CancellationToken ct)
    {
        if (codes.Count == 0) return [];
        await using var connection = await OpenAsync(ct);
        var results = await connection.QueryAsync<string>(new CommandDefinition(
            """
            SELECT DISTINCT a.material_code FROM material_code_application a
            LEFT JOIN material_master m ON m.id=a.material_id AND m.material_code=a.material_code
            WHERE a.material_code IN @codes AND a.status='Approved' AND a.bom_item_id IS NOT NULL
              AND (m.id IS NULL OR m.u9_sync_confirmed=0 OR NULLIF(TRIM(m.u9_item_code),'') IS NULL)
            """, new { codes }, cancellationToken: ct));
        return results.ToArray();
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindMaterialsByCodesAsync(IReadOnlyList<string> materialCodes, CancellationToken cancellationToken)
    {
        var requested = materialCodes.Where(code => !string.IsNullOrWhiteSpace(code)).Select(code => code.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (requested.Length == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE material_code IN @MaterialCodes", new { MaterialCodes = requested }, cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindMaterialsByDuplicateFieldsAsync(
        string? name,
        string? specification,
        string? brand,
        IReadOnlyList<string> fields,
        CancellationToken cancellationToken)
    {
        if (fields.Count == 0) return [];
        var clauses = new List<string>(fields.Count);
        foreach (var field in fields)
        {
            clauses.Add(field.ToUpperInvariant() switch
            {
                "NAME" => "name_lookup=UPPER(TRIM(@Name))",
                "SPECIFICATION" => "specification_lookup=UPPER(TRIM(@Specification))",
                "BRAND" => "UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @BrandNames",
                _ => throw new PdmRuleException("查重字段只支持名称、型号和品牌。")
            });
        }
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE " + string.Join(" AND ", clauses) + " ORDER BY material_code",
            new { Name = name?.Trim(), Specification = specification?.Trim(), BrandNames = await ReadEquivalentBrandNamesAsync(connection, brand, cancellationToken) },
            cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<IReadOnlyDictionary<Guid, string>> FindMaterialCodesBySourceBomItemsAsync(IReadOnlyList<Guid> bomItemIds, CancellationToken cancellationToken)
    {
        if (bomItemIds.Count == 0) return new Dictionary<Guid, string>();
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadBomCodesAsync(connection, null, bomItemIds, cancellationToken);
    }

    internal static async Task<IReadOnlyDictionary<Guid, string>> ReadBomCodesAsync(System.Data.Common.DbConnection connection,
        System.Data.Common.DbTransaction? transaction, IReadOnlyList<Guid> bomItemIds, CancellationToken cancellationToken)
    {
        var result = new Dictionary<Guid, string>();
        foreach (var ids in bomItemIds.Distinct().Chunk(1000))
        {
            var linked = await connection.QueryAsync<BomMaterialCodeRow>(new CommandDefinition("""
                SELECT link.bom_item_id AS BomItemId, COALESCE(material.u9_item_code, material.material_code) AS Code
                FROM bom_material_link link JOIN material_master material ON material.id=link.material_id
                WHERE link.bom_item_id IN @Ids
                """, new { Ids = ids }, transaction, cancellationToken: cancellationToken));
            foreach (var row in linked) result[row.BomItemId] = row.Code;
            var missing = ids.Where(id => !result.ContainsKey(id)).ToArray();
            if (missing.Length == 0) continue;
            var legacy = await connection.QueryAsync<BomMaterialCodeRow>(new CommandDefinition("""
                SELECT source_bom_item_id AS BomItemId, COALESCE(u9_item_code, material_code) AS Code
                FROM material_master WHERE source_bom_item_id IN @Ids ORDER BY created_at,id
                """, new { Ids = missing }, transaction, cancellationToken: cancellationToken));
            foreach (var row in legacy) result.TryAdd(row.BomItemId, row.Code);
        }
        return result;
    }
    private sealed record BomMaterialCodeRow(Guid BomItemId, string Code);

    public async Task<Guid?> FindMaterialSourceProjectAsync(Guid bomItemId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT project_id FROM bom_item WHERE id=@BomItemId AND bom_kind IN ('Standard','Electrical','NonStandard') AND deleted_at IS NULL AND is_manually_excluded=0 AND is_pending_removal=0",
            new { BomItemId = bomItemId }, cancellationToken: cancellationToken));
    }

    public async Task<bool> HasReleaseMaterialSyncEvidenceAsync(Guid packageId, Guid materialId, DateTimeOffset approvedAt,
        DateTimeOffset taskCreatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM audit_entry WHERE entity_id=@MaterialId AND action_name='material.release.approve'
                          AND occurred_at=@TaskCreatedAt AND JSON_UNQUOTE(JSON_EXTRACT(detail_json,'$.detail'))=@PackageId)
                OR EXISTS(SELECT 1 FROM audit_entry WHERE entity_id=@PackageId AND action_name='release-package.preview.retry'
                          AND occurred_at>=@ApprovedAt AND occurred_at<=@TaskCreatedAt)
            """, new { PackageId = packageId.ToString(), MaterialId = materialId.ToString(),
                ApprovedAt = approvedAt.UtcDateTime, TaskCreatedAt = taskCreatedAt.UtcDateTime }, cancellationToken: cancellationToken));
    }

    public async Task<PdmMaterial?> FindMaterialBySourceBomItemAsync(Guid bomItemId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + """
             WHERE id=COALESCE(
                 (SELECT material_id FROM bom_material_link WHERE bom_item_id=@BomItemId),
                 (SELECT origin.id FROM material_master origin WHERE origin.source_bom_item_id=@BomItemId ORDER BY origin.created_at LIMIT 1))
            """,
            new { BomItemId = bomItemId }, cancellationToken: cancellationToken));
        return row is null ? null : MapMaterial(row);
    }

    public async Task<IReadOnlyList<MaterialAttachment>> ListMaterialAttachmentsAsync(Guid materialId, MaterialAttachmentKind? kind, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialAttachmentRow>(new CommandDefinition(
            MaterialAttachmentSelect + " WHERE material_id=@MaterialId AND is_removed=0 AND (@Kind IS NULL OR attachment_kind=@Kind) ORDER BY version_number DESC,uploaded_at DESC",
            new { MaterialId = materialId, Kind = kind?.ToString() }, cancellationToken: cancellationToken));
        return rows.Select(MapMaterialAttachment).ToArray();
    }

    public async Task<MaterialAttachment?> FindMaterialAttachmentAsync(Guid attachmentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<MaterialAttachmentRow>(new CommandDefinition(
            MaterialAttachmentSelect + " WHERE id=@AttachmentId", new { AttachmentId = attachmentId }, cancellationToken: cancellationToken));
        return row is null ? null : MapMaterialAttachment(row);
    }

    public async Task<IReadOnlyList<MaterialAttachment>> FindMaterialAttachmentsByIdsAsync(IReadOnlyList<Guid> attachmentIds, CancellationToken cancellationToken)
    {
        if (attachmentIds.Count == 0) return [];
        await using var connection = await OpenAsync(cancellationToken);
        var result = new List<MaterialAttachment>(attachmentIds.Count);
        foreach (var ids in attachmentIds.Distinct().Chunk(500))
        {
            var rows = await connection.QueryAsync<MaterialAttachmentRow>(new CommandDefinition(
                MaterialAttachmentSelect + " WHERE id IN @Ids", new { Ids = ids }, cancellationToken: cancellationToken));
            result.AddRange(rows.Select(MapMaterialAttachment));
        }
        return result;
    }

    public async Task<MaterialAttachment> CreateMaterialAttachmentAsync(MaterialAttachment attachment, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var materialActive = await connection.ExecuteScalarAsync<bool?>(new CommandDefinition("SELECT NOT is_archived FROM material_master WHERE id=@MaterialId FOR UPDATE", new { attachment.MaterialId }, transaction, cancellationToken: cancellationToken));
        if (materialActive != true) throw new PdmRuleException("料品不存在或已停用，附件未入库。");
        if (attachment.Kind is MaterialAttachmentKind.Drawing2D or MaterialAttachmentKind.Model3D)
            attachment = attachment with { VersionNumber = await connection.ExecuteScalarAsync<int>(new CommandDefinition(
                "SELECT COALESCE(MAX(version_number),0)+1 FROM material_attachment WHERE material_id=@MaterialId AND attachment_kind=@Kind",
                new { attachment.MaterialId, Kind = attachment.Kind.ToString() }, transaction, cancellationToken: cancellationToken)) };
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO material_attachment(
                    id,material_id,attachment_kind,original_file_name,storage_root,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at,version_number)
                VALUES(@Id,@MaterialId,@Kind,@OriginalFileName,@StorageRoot,@StorageRelativePath,@FileLength,@Sha256,@UploadedBy,@UploadedAt,@VersionNumber)
                """, new
                {
                    attachment.Id,
                    attachment.MaterialId,
                    Kind = attachment.Kind.ToString(),
                    attachment.OriginalFileName,
                    attachment.StorageRoot,
                    attachment.StorageRelativePath,
                    attachment.FileLength,
                    attachment.Sha256,
                    attachment.UploadedBy,
                    attachment.VersionNumber,
                    UploadedAt = attachment.UploadedAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return attachment;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("料品附件已经存在。");
        }
    }

    public async Task<bool> DeleteMaterialAttachmentAsync(Guid materialId, Guid attachmentId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_attachment AS attachment
            INNER JOIN material_master AS material ON material.id=attachment.material_id
            SET attachment.is_removed=1
            WHERE attachment.id=@AttachmentId AND attachment.material_id=@MaterialId
              AND material.is_archived=0 AND attachment.is_removed=0 AND attachment.attachment_kind='Document'
            """, new { MaterialId = materialId, AttachmentId = attachmentId }, cancellationToken: cancellationToken)) == 1;
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByNameAsync(string name, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE approval_status='Approved' AND is_archived=0 AND name=@Name ORDER BY material_code",
            new { Name = name.Trim() }, cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsBySpecificationAsync(string specification, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE approval_status='Approved' AND is_archived=0 AND specification_lookup=UPPER(@Specification) ORDER BY material_code",
            new { Specification = specification.Trim() }, cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<IReadOnlyList<PdmMaterial>> FindApprovedMaterialsByBrandAndSpecificationAsync(string brand, string specification, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE approval_status='Approved' AND is_archived=0 AND UPPER(TRIM(brand)) COLLATE utf8mb4_0900_bin IN @BrandNames AND specification_lookup=UPPER(@Specification) ORDER BY material_code",
            new { BrandNames = await ReadEquivalentBrandNamesAsync(connection, brand, cancellationToken), Specification = specification.Trim() }, cancellationToken: cancellationToken));
        return rows.Select(MapMaterial).ToArray();
    }

    public async Task<IReadOnlyList<MaterialCodeApplication>> ListMaterialCodeApplicationsAsync(Guid? projectId, MaterialCodeApplicationStatus? status, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<MaterialCodeApplicationRow>(new CommandDefinition(
            MaterialCodeApplicationSelect + " WHERE (@ProjectId IS NULL OR project_id=@ProjectId) AND (@Status IS NULL OR status=@Status) ORDER BY requested_at DESC",
            new { ProjectId = projectId, Status = status?.ToString() }, cancellationToken: cancellationToken));
        var workflow = await LoadApplicationWorkflowAsync(connection, rows.ToArray(), cancellationToken);
        return rows.Select(row => MapMaterialCodeApplication(row, workflow.States, workflow.CompletedBomCodes)).ToArray();
    }

    public async Task<MaterialCodeApplication?> FindMaterialCodeApplicationAsync(Guid applicationId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<MaterialCodeApplicationRow>(new CommandDefinition(
            MaterialCodeApplicationSelect + " WHERE id=@ApplicationId", new { ApplicationId = applicationId }, cancellationToken: cancellationToken));
        if (row is null) return null;
        var workflow = await LoadApplicationWorkflowAsync(connection, [row], cancellationToken);
        return MapMaterialCodeApplication(row, workflow.States, workflow.CompletedBomCodes);
    }

    public async Task<IReadOnlyList<MaterialCodeApplication>> ListApprovedMaterialCodeApplicationsForMaterialAsync(Guid materialId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<MaterialCodeApplicationRow>(new CommandDefinition(
            MaterialCodeApplicationSelect + " WHERE material_id=@MaterialId AND status='Approved' ORDER BY requested_at DESC",
            new { MaterialId = materialId }, cancellationToken: cancellationToken))).ToArray();
        var workflow = await LoadApplicationWorkflowAsync(connection, rows, cancellationToken);
        return rows.Select(row => MapMaterialCodeApplication(row, workflow.States, workflow.CompletedBomCodes)).ToArray();
    }

    public async Task<MaterialCodeApplication?> FindPendingMaterialCodeApplicationByBomItemAsync(Guid bomItemId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<MaterialCodeApplicationRow>(new CommandDefinition(
            MaterialCodeApplicationSelect + " WHERE bom_item_id=@BomItemId AND status='Pending' ORDER BY requested_at DESC LIMIT 1",
            new { BomItemId = bomItemId }, cancellationToken: cancellationToken));
        return row is null ? null : MapMaterialCodeApplication(row, new Dictionary<Guid, ApplicationWorkflowAudit>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
    }

    public async Task<MaterialCodeApplication> CreateMaterialCodeApplicationAsync(MaterialCodeApplication application, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO material_code_application(id,project_id,bom_item_id,bom_header_kind,status,requested_by,requested_at,material_id,material_code,row_version,approval_workflow_json,company_id,source_project_code,source_project_name,request_snapshot,header_project_id) VALUES(@Id,@ProjectId,@BomItemId,@BomHeaderKind,@Status,@RequestedBy,@RequestedAt,@MaterialId,@MaterialCode,@RowVersion,@ApprovalWorkflowJson,@CompanyId,@ProjectCode,@ProjectName,@RequestSnapshot,@HeaderProjectId)",
            new
            {
                application.Id,
                application.ProjectId,
                application.BomItemId,
                BomHeaderKind = application.BomHeaderKind?.ToString(),
                HeaderProjectId = application.BomHeaderKind is null ? (Guid?)null : application.ProjectId,
                Status = application.Status.ToString(),
                application.RequestedBy,
                RequestedAt = application.RequestedAt.UtcDateTime,
                application.MaterialId,
                application.MaterialCode,
                application.RowVersion,
                application.CompanyId,
                application.ProjectCode,
                application.ProjectName,
                RequestSnapshot = application.RequestSnapshot is null ? null : JsonSerializer.Serialize(application.RequestSnapshot, jsonOptions),
                ApprovalWorkflowJson = application.ApprovalWorkflow is null ? null : JsonSerializer.Serialize(application.ApprovalWorkflow, jsonOptions)
            }, cancellationToken: cancellationToken));
        return application;
    }

    public async Task<MaterialCodeApplication> DecideMaterialCodeApplicationAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApplicationStatus status, string actor, string? comment, Guid? materialId, string? materialCode, DateTimeOffset decidedAt, CancellationToken cancellationToken, MaterialCodeApprovalSnapshot? approvalWorkflow = null, BomMaterialCodeWriteback? writeback = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        if (writeback is { Item: var item })
        {
            writeback.Validate(status, materialId, materialCode);
            await MySqlPdmRepository.WriteBomMaterialCodeAsync(connection, transaction,
                item.ProjectId, item.Id, materialCode!, cancellationToken, null, item);
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO bom_material_link(bom_item_id,material_id,linked_by,linked_at) VALUES(@Id,@MaterialId,@Actor,@LinkedAt)
                ON DUPLICATE KEY UPDATE material_id=VALUES(material_id),linked_by=VALUES(linked_by),linked_at=VALUES(linked_at)
                """, new { item.Id, MaterialId = materialId, Actor = actor, LinkedAt = decidedAt.UtcDateTime }, transaction,
                cancellationToken: cancellationToken));
        }
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE material_code_application SET status=@Status,decided_by=@Actor,decided_at=@DecidedAt,decision_comment=@Comment,material_id=@MaterialId,material_code=@MaterialCode,approval_workflow_json=COALESCE(@ApprovalWorkflowJson,approval_workflow_json),row_version=row_version+1 WHERE id=@ApplicationId AND status='Pending' AND row_version=@ExpectedRowVersion AND (@ItemId IS NULL OR (project_id=@ProjectId AND bom_item_id=@ItemId AND bom_header_kind IS NULL))",
            new { ItemId = writeback?.Item.Id, ProjectId = writeback?.Item.ProjectId, ApplicationId = applicationId, ExpectedRowVersion = expectedRowVersion, Status = status.ToString(), Actor = actor, DecidedAt = decidedAt.UtcDateTime, Comment = comment, MaterialId = materialId, MaterialCode = materialCode, ApprovalWorkflowJson = approvalWorkflow is null ? null : JsonSerializer.Serialize(approvalWorkflow, jsonOptions) }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料号申请已由其他标准化人员处理，请刷新后重试。");
        await transaction.CommitAsync(cancellationToken);
        return await FindMaterialCodeApplicationAsync(applicationId, cancellationToken) ?? throw new PdmNotFoundException("料号申请不存在。");
    }

    public async Task<MaterialCodeApplication> AdvanceMaterialCodeApprovalAsync(Guid applicationId, long expectedRowVersion, MaterialCodeApprovalSnapshot approvalWorkflow, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE material_code_application SET approval_workflow_json=@Json,row_version=row_version+1 WHERE id=@Id AND status='Pending' AND row_version=@Version",
            new { Id = applicationId, Version = expectedRowVersion, Json = JsonSerializer.Serialize(approvalWorkflow, jsonOptions) }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("审批节点已由其他人处理，请刷新后重试。");
        return await FindMaterialCodeApplicationAsync(applicationId, cancellationToken) ?? throw new PdmNotFoundException("料号申请不存在。");
    }

    public async Task RecordMaterialCodeApplicationWorkflowAsync(
        Guid applicationId,
        MaterialCodeWorkflowState state,
        string actor,
        DateTimeOffset occurredAt,
        string detail,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var exists = await connection.QuerySingleAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM material_code_application WHERE id=@ApplicationId",
            new { ApplicationId = applicationId }, cancellationToken: cancellationToken));
        if (exists != 1) throw new PdmNotFoundException("料号申请不存在。");
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
            VALUES(@Id,@OccurredAt,@Actor,@ActionName,@EntityType,@EntityId,@DetailJson)
            """,
            new
            {
                Id = Guid.NewGuid(),
                OccurredAt = occurredAt.UtcDateTime,
                Actor = actor,
                ActionName = $"material-code.application.workflow.{state.ToString().ToLowerInvariant()}",
                EntityType = nameof(MaterialCodeApplication),
                EntityId = applicationId.ToString(),
                DetailJson = JsonSerializer.Serialize(new { detail }, jsonOptions)
            }, cancellationToken: cancellationToken));
    }

    private const string RemovalReferences = """
        SELECT (SELECT COUNT(*) FROM bom_material_link WHERE material_id=@MaterialId)
             + EXISTS(SELECT 1 FROM material_master WHERE id=@MaterialId AND source_bom_item_id IS NOT NULL)
             + (SELECT COUNT(*) FROM material_attachment WHERE material_id=@MaterialId)
             + (SELECT COUNT(*) FROM project_bom_header WHERE material_id=@MaterialId)
             + (SELECT COUNT(*) FROM bom_version WHERE mother_material_id=@MaterialId)
             + (SELECT COUNT(*) FROM material_code_application WHERE material_id=@MaterialId)
        """;

    public async Task<bool> HasMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken) =>
        await CountMaterialReferencesAsync(materialId, cancellationToken) > 0;

    public async Task<int> CountMaterialReferencesAsync(Guid materialId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await connection.QuerySingleAsync<int>(new CommandDefinition(
            RemovalReferences, new { MaterialId = materialId }, cancellationToken: cancellationToken));
    }

    public async Task<string> ReserveNextMaterialCodeAsync(MaterialCategory category, long minimumCurrentSequence, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO material_code_counter(u9_category_code,current_value,updated_at)
                SELECT @CounterScope,
                       COALESCE(MAX(CASE
                           WHEN material_code LIKE CONCAT(@NumberPrefix,'%')
                            AND CHAR_LENGTH(material_code)=CHAR_LENGTH(@NumberPrefix)+@SequenceLength
                            AND RIGHT(material_code,@SequenceLength) REGEXP '^[0-9]+$'
                           THEN CAST(RIGHT(material_code,@SequenceLength) AS UNSIGNED)
                           ELSE 0 END),0),
                       UTC_TIMESTAMP(6)
                FROM material_master
                ON DUPLICATE KEY UPDATE u9_category_code=u9_category_code
            """, new { category.CounterScope, category.NumberPrefix, category.SequenceLength }, transaction, cancellationToken: cancellationToken));
        var storedValue = await connection.QuerySingleAsync<long>(new CommandDefinition(
            "SELECT current_value FROM material_code_counter WHERE u9_category_code=@CounterScope FOR UPDATE",
            new { category.CounterScope }, transaction, cancellationToken: cancellationToken));
        var currentValue = Math.Max(storedValue, minimumCurrentSequence);
        var maximum = MaximumSequence(category.SequenceLength);
        if (currentValue >= maximum) throw new PdmRuleException($"分类 {category.Code} 的物料编码流水已用尽。");

        var nextValue = currentValue + 1;
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE material_code_counter SET current_value=@NextValue,updated_at=UTC_TIMESTAMP(6) WHERE u9_category_code=@CounterScope",
            new { category.CounterScope, NextValue = nextValue }, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return $"{category.NumberPrefix}{nextValue.ToString($"D{category.SequenceLength}")}";
    }

    public async Task<long> GetMaterialCodeStartSequenceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var value = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='material_code_start_sequence'",
            cancellationToken: cancellationToken));
        return long.TryParse(value, out var parsed) ? parsed : 1_000_000;
    }

    public async Task<long> SaveMaterialCodeStartSequenceAsync(long startSequence, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('material_code_start_sequence',@Value,@UpdatedAt)
            ON DUPLICATE KEY UPDATE setting_value=VALUES(setting_value),updated_at=VALUES(updated_at)
            """,
            new { Value = startSequence.ToString(System.Globalization.CultureInfo.InvariantCulture), UpdatedAt = updatedAt.UtcDateTime },
            cancellationToken: cancellationToken));
        return startSequence;
    }

    public async Task<IReadOnlyList<MaterialApprovalRule>> GetMaterialApprovalRulesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var value = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='material_approval_rules'",
            cancellationToken: cancellationToken));
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            return JsonSerializer.Deserialize<MaterialApprovalRule[]>(value, jsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<MaterialApprovalRule>> SaveMaterialApprovalRulesAsync(IReadOnlyList<MaterialApprovalRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('material_approval_rules',@Value,@UpdatedAt)
            ON DUPLICATE KEY UPDATE setting_value=VALUES(setting_value),updated_at=VALUES(updated_at)
            """,
            new { Value = JsonSerializer.Serialize(rules, jsonOptions), UpdatedAt = updatedAt.UtcDateTime },
            cancellationToken: cancellationToken));
        return rules;
    }

    public async Task<IReadOnlyList<MaterialDuplicateRule>> GetMaterialDuplicateRulesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var value = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='material_duplicate_rules'",
            cancellationToken: cancellationToken));
        if (string.IsNullOrWhiteSpace(value)) return [];
        try
        {
            return JsonSerializer.Deserialize<MaterialDuplicateRule[]>(value, jsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public async Task<IReadOnlyList<MaterialDuplicateRule>> SaveMaterialDuplicateRulesAsync(IReadOnlyList<MaterialDuplicateRule> rules, DateTimeOffset updatedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('material_duplicate_rules',@Value,@UpdatedAt)
            ON DUPLICATE KEY UPDATE setting_value=VALUES(setting_value),updated_at=VALUES(updated_at)
            """,
            new { Value = JsonSerializer.Serialize(rules, jsonOptions), UpdatedAt = updatedAt.UtcDateTime },
            cancellationToken: cancellationToken));
        return rules;
    }

    public async Task<PdmMaterial> CreateMaterialAsync(PdmMaterial material, MaterialCategory category, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(material.MaterialCode)) throw new PdmRuleException("物料编码尚未预留。");
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            var saved = material with { CategoryCode = category.Code };
            await InsertMaterialAsync(connection, null, saved, cancellationToken);
            return saved;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("预留的PLM物料编码已被占用，请重试。");
        }
    }

    internal static async Task InsertMaterialAsync(MySqlConnection connection, MySqlTransaction? transaction,
        PdmMaterial material, CancellationToken cancellationToken)
    {
        var parameters = new DynamicParameters(MaterialParameters(material));
        parameters.Add("U9IsEffective", material.U9IsEffective);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO material_master(
                id,material_code,name,material_kind,supply_mode,unit_code,specification,material,remark,brand,surface_treatment,purchase_link,selection_advice,reference_price,model_3d_link,document_link,is_recommended,
                weight,weight_unit,source_bom_item_id,approval_status,approved_by,approved_at,u9_category_code,u9_item_id,u9_item_code,u9_sync_confirmed,
                source_system,master_owner,last_u9_synced_at,sync_status,created_by,created_at,updated_by,updated_at,row_version,category_code,is_archived,archived_by,archived_at,u9_is_effective)
            VALUES(
                @Id,@MaterialCode,@Name,@MaterialKind,@SupplyMode,@UnitCode,@Specification,@Material,@Remark,@Brand,@SurfaceTreatment,@PurchaseLink,@SelectionAdvice,@ReferencePrice,@Model3DLink,@DocumentLink,@IsRecommended,
                @Weight,@WeightUnit,@SourceBomItemId,@ApprovalStatus,@ApprovedBy,@ApprovedAt,@U9CategoryCode,@U9ItemId,@U9ItemCode,@U9SyncConfirmed,
                @SourceSystem,@MasterOwner,@LastU9SyncedAt,@SyncStatus,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,@RowVersion,@CategoryCode,@IsArchived,@ArchivedBy,@ArchivedAt,@U9IsEffective)
            """, parameters, transaction, cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<PdmMaterial>> CreateMaterialsAsync(IReadOnlyList<MaterialCreation> creations, CancellationToken cancellationToken)
    {
        if (creations.Count == 0) return [];
        if (creations.Any(item => string.IsNullOrWhiteSpace(item.Material.MaterialCode))) throw new PdmRuleException("物料编码尚未预留。");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var saved = creations.Select(item => item.Material with { CategoryCode = item.Category.Code }).ToArray();
        try
        {
            foreach (var material in saved)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO material_master(
                        id,material_code,name,material_kind,supply_mode,unit_code,specification,material,remark,brand,surface_treatment,purchase_link,selection_advice,reference_price,model_3d_link,document_link,is_recommended,
                        weight,weight_unit,source_bom_item_id,approval_status,approved_by,approved_at,u9_category_code,u9_item_id,u9_item_code,u9_sync_confirmed,
                        source_system,master_owner,last_u9_synced_at,sync_status,created_by,created_at,updated_by,updated_at,row_version,category_code,is_archived,archived_by,archived_at)
                    VALUES(
                        @Id,@MaterialCode,@Name,@MaterialKind,@SupplyMode,@UnitCode,@Specification,@Material,@Remark,@Brand,@SurfaceTreatment,@PurchaseLink,@SelectionAdvice,@ReferencePrice,@Model3DLink,@DocumentLink,@IsRecommended,
                        @Weight,@WeightUnit,@SourceBomItemId,@ApprovalStatus,@ApprovedBy,@ApprovedAt,@U9CategoryCode,@U9ItemId,@U9ItemCode,@U9SyncConfirmed,
                        @SourceSystem,@MasterOwner,@LastU9SyncedAt,@SyncStatus,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,@RowVersion,@CategoryCode,@IsArchived,@ArchivedBy,@ArchivedAt)
                    """, MaterialParameters(material), transaction, cancellationToken: cancellationToken));
            }
            await transaction.CommitAsync(cancellationToken);
            return saved;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("批量导入时预留的PLM物料编码或料品数据发生冲突，请重新预检后再试。");
        }
    }

    public async Task<PdmMaterial> UpsertU9MaterialAsync(PdmMaterial material, CancellationToken cancellationToken)
    {
        if (material.SourceSystem != MaterialDataSource.U9C)
            throw new PdmRuleException("U9C对账资料必须标记原始来源。");

        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var previous = await connection.QuerySingleOrDefaultAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE material_code=@MaterialCode FOR UPDATE", new { material.MaterialCode }, transaction, cancellationToken: cancellationToken));
        var merged = MaterialMasterReconciliation.Merge(previous is null ? null : MapMaterial(previous), material);
        var parameters = new DynamicParameters(MaterialParameters(merged));
        parameters.Add("U9ReconciliationMessage", merged.U9ReconciliationMessage);
        parameters.Add("U9ReconciledAt", merged.U9ReconciledAt?.UtcDateTime);
        parameters.Add("U9IsEffective", merged.U9IsEffective);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO material_master(
                id,material_code,name,material_kind,supply_mode,unit_code,specification,material,remark,brand,surface_treatment,purchase_link,selection_advice,reference_price,model_3d_link,document_link,is_recommended,
                weight,weight_unit,source_bom_item_id,approval_status,approved_by,approved_at,u9_category_code,u9_item_id,u9_item_code,u9_sync_confirmed,
                source_system,master_owner,last_u9_synced_at,sync_status,created_by,created_at,updated_by,updated_at,row_version,category_code,is_archived,archived_by,archived_at)
            VALUES(
                @Id,@MaterialCode,@Name,@MaterialKind,@SupplyMode,@UnitCode,@Specification,@Material,@Remark,@Brand,@SurfaceTreatment,@PurchaseLink,@SelectionAdvice,@ReferencePrice,@Model3DLink,@DocumentLink,@IsRecommended,
                @Weight,@WeightUnit,@SourceBomItemId,@ApprovalStatus,@ApprovedBy,@ApprovedAt,@U9CategoryCode,@U9ItemId,@U9ItemCode,@U9SyncConfirmed,
                @SourceSystem,@MasterOwner,@LastU9SyncedAt,@SyncStatus,@CreatedBy,@CreatedAt,@UpdatedBy,@UpdatedAt,@RowVersion,@CategoryCode,@IsArchived,@ArchivedBy,@ArchivedAt)
            ON DUPLICATE KEY UPDATE
                u9_item_id=VALUES(u9_item_id),u9_item_code=VALUES(u9_item_code),u9_sync_confirmed=VALUES(u9_sync_confirmed),
                row_version=VALUES(row_version),master_owner='Pdm',last_u9_synced_at=VALUES(last_u9_synced_at)
            """, parameters, transaction, cancellationToken: cancellationToken));
        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE material_master SET u9_reconciliation_message=@U9ReconciliationMessage,u9_reconciled_at=@U9ReconciledAt,u9_is_effective=@U9IsEffective WHERE material_code=@MaterialCode",
            parameters, transaction, cancellationToken: cancellationToken));
        await transaction.CommitAsync(cancellationToken);
        return await FindMaterialByCodeAsync(material.MaterialCode, cancellationToken)
            ?? throw new PdmRuleException("U9C料品导入后未能回读PLM主档。");
    }

    public async Task<int> RecordMissingU9MaterialsAsync(
        string categoryCode,
        DateTimeOffset synchronizedSince,
        string actor,
        DateTimeOffset archivedAt,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? verifiedMissing = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await RecordMissingAsync(connection, null, categoryCode, synchronizedSince, archivedAt, verifiedMissing, cancellationToken);
    }

    private static async Task<int> RecordMissingAsync(MySqlConnection connection, MySqlTransaction? tx, string categoryCode,
        DateTimeOffset synchronizedSince, DateTimeOffset archivedAt, IReadOnlyCollection<string>? verifiedMissing,
        CancellationToken cancellationToken)
    {
        if (verifiedMissing is { Count: 0 }) return 0;
        return await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE material_master
            SET u9_reconciliation_message=@MissingMessage,
                u9_reconciled_at=@ArchivedAt,u9_is_effective=NULL
            WHERE (u9_sync_confirmed=1 OR source_system='U9C') AND category_code=@CategoryCode
              AND (last_u9_synced_at IS NULL OR last_u9_synced_at<@SynchronizedSince)
              AND (@all=1 OR material_code IN
                (SELECT code FROM JSON_TABLE(@codes,'$[*]' COLUMNS(code VARCHAR(160) PATH '$')) verified))
            """,
            new
            {
                all = verifiedMissing == null,
                codes = JsonSerializer.Serialize(verifiedMissing ?? []),
                MissingMessage = MaterialMasterReconciliation.MissingItem,
                CategoryCode = categoryCode,
                ArchivedAt = archivedAt.UtcDateTime,
                SynchronizedSince = synchronizedSince.UtcDateTime
            },
            tx, cancellationToken: cancellationToken));
    }

    public async Task MarkU9MaterialsObservedAsync(
        string categoryCode,
        IReadOnlyCollection<string> materialCodes,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        var normalizedCodes = materialCodes
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (normalizedCodes.Length == 0) return;

        await using var connection = await OpenAsync(cancellationToken);
        foreach (var codeBatch in normalizedCodes.Chunk(500))
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET last_u9_synced_at=GREATEST(COALESCE(last_u9_synced_at,@ObservedAt),@ObservedAt)
                WHERE (u9_sync_confirmed=1 OR source_system='U9C') AND category_code=@CategoryCode AND material_code IN @MaterialCodes
                """,
                new
                {
                    CategoryCode = categoryCode,
                    MaterialCodes = codeBatch,
                    ObservedAt = observedAt.UtcDateTime
                },
                cancellationToken: cancellationToken));
        }
    }

    public async Task<PdmMaterial> UpdateMaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master AS current_material
                SET name=@Name,material_kind=@MaterialKind,supply_mode=@SupplyMode,unit_code=@UnitCode,
                    specification=@Specification,material=@Material,remark=@Remark,brand=@Brand,surface_treatment=@SurfaceTreatment,purchase_link=@PurchaseLink,
                    selection_advice=@SelectionAdvice,reference_price=@ReferencePrice,model_3d_link=@Model3DLink,document_link=@DocumentLink,is_recommended=@IsRecommended,
                    weight=@Weight,weight_unit=@WeightUnit,category_code=@CategoryCode,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1
                WHERE id=@Id AND row_version=@ExpectedRowVersion AND approval_status='Draft' AND is_archived=0
                """, new
                {
                    material.Id,
                    material.Name,
                    MaterialKind = material.Kind.ToString(),
                    SupplyMode = material.SupplyMode.ToString(),
                    material.UnitCode,
                    material.Specification,
                    material.Material,
                    material.Remark,
                    material.Brand,
                    material.SurfaceTreatment,
                    material.PurchaseLink,
                    material.SelectionAdvice,
                    material.ReferencePrice,
                    material.Model3DLink,
                    material.DocumentLink,
                    material.IsRecommended,
                    material.Weight,
                    material.WeightUnit,
                    material.CategoryCode,
                    material.UpdatedBy,
                    UpdatedAt = material.UpdatedAt.UtcDateTime,
                    ExpectedRowVersion = expectedRowVersion
                }, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("物料主档已被批准或被其他用户修改，请刷新后重试。");
            return (await FindMaterialAsync(connection, null, material.Id, cancellationToken))!;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("PLM物料编码已存在。");
        }
    }

    public async Task<PdmMaterial> ReplaceMaterialImagesAsync(PdmMaterial material, IReadOnlyList<Guid> attachmentIds, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_master SET cover_image_attachment_id=@CoverImageAttachmentId,
                updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1
            WHERE id=@Id AND row_version=@ExpectedRowVersion AND is_archived=0
            """, new { material.Id, material.CoverImageAttachmentId, material.UpdatedBy, UpdatedAt = material.UpdatedAt.UtcDateTime, ExpectedRowVersion = expectedRowVersion }, transaction, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料品已停用或被其他用户修改，请刷新后重试。");
        var images = (await connection.QueryAsync<Guid>(new CommandDefinition("SELECT id FROM material_attachment WHERE material_id=@Id AND attachment_kind='CoverImage' FOR UPDATE", new { material.Id }, transaction, cancellationToken: cancellationToken))).ToHashSet();
        if (attachmentIds.Any(id => !images.Contains(id))) throw new PdmConflictException("替换图片已变化，请刷新后重试。");
        foreach (var id in images.Except(attachmentIds))
            await connection.ExecuteAsync(new CommandDefinition("DELETE FROM material_attachment WHERE id=@Id AND material_id=@MaterialId AND attachment_kind='CoverImage'", new { Id = id, MaterialId = material.Id }, transaction, cancellationToken: cancellationToken));
        var saved = (await FindMaterialAsync(connection, transaction, material.Id, cancellationToken))!;
        await transaction.CommitAsync(cancellationToken);
        return saved;
    }

    public async Task<PdmMaterial> UpdatePlmMetadataAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE material_master
            SET selection_advice=@SelectionAdvice,reference_price=@ReferencePrice,model_3d_link=@Model3DLink,
                document_link=@DocumentLink,is_recommended=@IsRecommended,cover_image_attachment_id=@CoverImageAttachmentId,
                updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1
            WHERE id=@Id AND row_version=@ExpectedRowVersion AND is_archived=0
            """, new
            {
                material.Id,
                material.SelectionAdvice,
                material.ReferencePrice,
                material.Model3DLink,
                material.DocumentLink,
                material.IsRecommended,
                material.CoverImageAttachmentId,
                material.UpdatedBy,
                UpdatedAt = material.UpdatedAt.UtcDateTime,
                ExpectedRowVersion = expectedRowVersion
            }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料品已停用或被其他用户修改，请刷新后重试。");
        return (await FindMaterialAsync(connection, null, material.Id, cancellationToken))!;
    }

    public async Task<PdmMaterial> ClassifyU9MaterialAsync(PdmMaterial material, long expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE material_master SET material_kind=@Kind,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1
            WHERE id=@Id AND row_version=@ExpectedRowVersion AND material_kind='Unclassified'
              AND source_system='U9C' AND approval_status='Approved' AND is_archived=0
            """, new { material.Id, Kind = material.Kind.ToString(), material.UpdatedBy,
                UpdatedAt = material.UpdatedAt.UtcDateTime, ExpectedRowVersion = expectedRowVersion }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料品状态已变化，请刷新后再归类。");
        return (await FindMaterialAsync(connection, null, material.Id, cancellationToken))!;
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> UpdateAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        MaterialSyncTask task,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master AS current_material
                SET name=@Name,material_kind=@MaterialKind,supply_mode=@SupplyMode,unit_code=@UnitCode,
                    specification=@Specification,material=@Material,remark=@Remark,brand=@Brand,surface_treatment=@SurfaceTreatment,purchase_link=@PurchaseLink,
                    selection_advice=@SelectionAdvice,reference_price=@ReferencePrice,model_3d_link=@Model3DLink,document_link=@DocumentLink,is_recommended=@IsRecommended,
                    weight=@Weight,weight_unit=@WeightUnit,category_code=@CategoryCode,u9_category_code=@CategoryCode,
                    sync_status=@SyncStatus,updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1,
                    master_owner='Pdm',is_archived=@IsArchived,archived_by=@ArchivedBy,archived_at=@ArchivedAt,
                    u9_reconciliation_message=@U9ReconciliationMessage,u9_reconciled_at=@U9ReconciledAt,u9_is_effective=@U9IsEffective
                WHERE id=@Id AND row_version=@ExpectedRowVersion AND (approval_status='Approved' OR @AvailabilityChange=1)
                  AND sync_status<>'Pending' AND (is_archived=0 OR @AvailabilityChange=1 OR @ArchivedReconciliation=1)
                  AND NOT EXISTS(
                      SELECT 1 FROM u9_material_sync_task AS active_task
                      WHERE active_task.material_id=current_material.id AND active_task.status='Pending'
                  )
                """, new
                {
                    material.Id,
                    SyncStatus = task.Status.ToString(),
                    AvailabilityChange = task.Operation == MaterialSyncOperation.SetAvailability,
                    ArchivedReconciliation = task.Operation == MaterialSyncOperation.Update && material.U9ReconciledAt.HasValue,
                    material.IsArchived,
                    material.ArchivedBy,
                    ArchivedAt = material.ArchivedAt?.UtcDateTime,
                    material.U9ReconciliationMessage,
                    U9ReconciledAt = material.U9ReconciledAt?.UtcDateTime,
                    material.U9IsEffective,
                    material.Name,
                    MaterialKind = material.Kind.ToString(),
                    SupplyMode = material.SupplyMode.ToString(),
                    material.UnitCode,
                    material.Specification,
                    material.Material,
                    material.Remark,
                    material.Brand,
                    material.SurfaceTreatment,
                    material.PurchaseLink,
                    material.SelectionAdvice,
                    material.ReferencePrice,
                    material.Model3DLink,
                    material.DocumentLink,
                    material.IsRecommended,
                    material.Weight,
                    material.WeightUnit,
                    material.CategoryCode,
                    material.UpdatedBy,
                    UpdatedAt = material.UpdatedAt.UtcDateTime,
                    ExpectedRowVersion = expectedRowVersion
                }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("料品不是可变更状态或已被其他用户修改，请刷新后重试。");
            if (task.Operation == MaterialSyncOperation.Create)
            {
                var approvalId = await connection.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition("""
                    SELECT material_code_application_id FROM u9_material_sync_task
                    WHERE material_id=@Id AND operation='Create' AND status NOT IN ('Succeeded','Superseded')
                    ORDER BY created_at DESC LIMIT 1
                    """, new { material.Id }, transaction, cancellationToken: cancellationToken));
                task = task with { MaterialCodeApplicationId = approvalId };
            }
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_task
                SET status='Superseded',next_attempt_at=NULL,last_error='料品已编辑，旧请求已废止。',updated_at=@UpdatedAt
                WHERE material_id=@MaterialId AND status<>'Succeeded'
                """, new { MaterialId = material.Id, UpdatedAt = audit.OccurredAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO u9_material_sync_task(
                    id,material_id,operation,status,correlation_id,payload_json,payload_sha256,attempt_count,next_attempt_at,last_error,
                    response_preview,u9_item_id,u9_item_code,created_at,updated_at,material_code_application_id)
                VALUES(@Id,@MaterialId,@Operation,@Status,@CorrelationId,@PayloadJson,@PayloadSha256,@AttemptCount,@NextAttemptAt,@LastError,
                    @ResponsePreview,@U9ItemId,@U9ItemCode,@CreatedAt,@UpdatedAt,@MaterialCodeApplicationId)
                """, TaskParameters(task), transaction, cancellationToken: cancellationToken));
            await InsertAuditAsync(connection, transaction, audit, cancellationToken);
            var saved = (await FindMaterialAsync(connection, transaction, material.Id, cancellationToken))!;
            await transaction.CommitAsync(cancellationToken);
            return (saved, task);
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("相同内容的U9C同步任务已经存在。");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<PdmMaterial> ArchiveMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset archivedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE material_master
            SET is_archived=1,archived_by=@Actor,archived_at=@ArchivedAt,updated_by=@Actor,updated_at=@ArchivedAt,row_version=row_version+1
            WHERE id=@MaterialId AND row_version=@ExpectedRowVersion AND is_archived=0
            """, new { MaterialId = materialId, ExpectedRowVersion = expectedRowVersion, Actor = actor, ArchivedAt = archivedAt.UtcDateTime }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料品已归档或已被其他用户修改，请刷新后重试。");
        return (await FindMaterialAsync(materialId, cancellationToken))!;
    }

    public async Task<PdmMaterial> ReactivateMaterialAsync(Guid materialId, long expectedRowVersion, string actor, DateTimeOffset reactivatedAt, CancellationToken cancellationToken, bool u9StateConfirmed = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE material_master
            SET is_archived=0,archived_by=NULL,archived_at=NULL,updated_by=@Actor,updated_at=@ReactivatedAt,
                last_u9_synced_at=IF(@U9StateConfirmed=1,@ReactivatedAt,last_u9_synced_at),row_version=row_version+1
            WHERE id=@MaterialId AND row_version=@ExpectedRowVersion AND is_archived=1
            """, new { MaterialId = materialId, ExpectedRowVersion = expectedRowVersion, Actor = actor, ReactivatedAt = reactivatedAt.UtcDateTime, U9StateConfirmed = u9StateConfirmed }, cancellationToken: cancellationToken));
        if (affected != 1) throw new PdmConflictException("料品已启用或已被其他用户修改，请刷新后重试。");
        return (await FindMaterialAsync(materialId, cancellationToken))!;
    }

    public async Task<IReadOnlyList<string>> ListUnobservedU9CodesAsync(string categoryCode, DateTimeOffset synchronizedSince, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<string>(new CommandDefinition("SELECT material_code FROM material_master" +
            " WHERE (u9_sync_confirmed=1 OR source_system='U9C') AND category_code=@CategoryCode AND (last_u9_synced_at IS NULL OR last_u9_synced_at<@SynchronizedSince)",
            new { CategoryCode = categoryCode, SynchronizedSince = synchronizedSince.UtcDateTime }, cancellationToken: cancellationToken));
        return rows.ToArray();
    }

    public async Task<PdmMaterial> DeleteLocalMaterialAsync(Guid materialId, long expectedRowVersion, bool u9AbsenceConfirmed, CancellationToken cancellationToken)
    {
        if (!u9AbsenceConfirmed) throw new PdmRuleException("尚未实时确认U9C不存在，不能删除料品。");
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var existing = await FindMaterialAsync(connection, transaction, materialId, cancellationToken)
                ?? throw new PdmNotFoundException("物料主档不存在。");
            if (existing.RowVersion != expectedRowVersion)
                throw new PdmConflictException("物料主档已被其他用户修改，请刷新后重试。");
            if (existing.SourceSystem != MaterialDataSource.Pdm || existing.MasterOwner != MaterialMasterOwner.Pdm)
                throw new PdmRuleException("只有PLM来源且PLM主控的料品可以删除。");
            var referenced = await connection.QuerySingleAsync<int>(new CommandDefinition(
                RemovalReferences,
                new { MaterialId = materialId }, transaction, cancellationToken: cancellationToken));
            if (referenced > 0)
                throw new PdmRuleException("料品已被BOM引用或来源于BOM，不能删除；可改为停用。");
            var pendingTaskId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT id FROM u9_material_sync_task WHERE material_id=@MaterialId AND status='Pending' LIMIT 1 FOR UPDATE",
                new { MaterialId = materialId }, transaction, cancellationToken: cancellationToken));
            if (pendingTaskId is not null)
                throw new PdmRuleException("U9C同步请求正在执行，结果确认前不能删除。");

            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM u9_material_sync_task WHERE material_id=@MaterialId",
                new { MaterialId = materialId }, transaction, cancellationToken: cancellationToken));
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM material_master WHERE id=@MaterialId AND row_version=@ExpectedRowVersion",
                new { MaterialId = materialId, ExpectedRowVersion = expectedRowVersion }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("料品同步状态或数据版本已变化，请刷新后重试。");
            await transaction.CommitAsync(cancellationToken);
            return existing;
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task LinkBomItemsAsync(IReadOnlyList<Guid> bomItemIds, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken, IReadOnlyList<BomItem>? expectedRows = null)
    {
        var ids = bomItemIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        var parameters = new DynamicParameters(new { MaterialId = materialId, Actor = actor, LinkedAt = linkedAt.UtcDateTime });
        for (var index = 0; index < ids.Length; index++) parameters.Add($"Id{index}", ids[index]);
        var values = string.Join(",", Enumerable.Range(0, ids.Length).Select(index => $"(@Id{index},@MaterialId,@Actor,@LinkedAt)"));
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        if (expectedRows is not null)
            await MySqlPdmRepository.CheckReviewRowsAsync(connection, tx, expectedRows[0].ProjectId, ids, cancellationToken, expectedRows: expectedRows);
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO bom_material_link(bom_item_id,material_id,linked_by,linked_at) VALUES" + values +
            " ON DUPLICATE KEY UPDATE material_id=VALUES(material_id),linked_by=VALUES(linked_by),linked_at=VALUES(linked_at)",
            parameters, tx, cancellationToken: cancellationToken));
        await QueueBomValidationAsync(connection, tx, ids, cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    private static Task QueueBomValidationAsync(MySqlConnection connection, MySqlTransaction tx, Guid[] ids, CancellationToken ct) =>
        connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO material_validation_work(project_id) SELECT DISTINCT project_id FROM bom_item WHERE id IN @ids
            ON DUPLICATE KEY UPDATE project_id=VALUES(project_id)
            """, new { ids }, tx, cancellationToken: ct));

    public Task LinkBomItemAsync(Guid bomItemId, Guid materialId, string actor, DateTimeOffset linkedAt, CancellationToken cancellationToken) =>
        LinkBomItemsAsync([bomItemId], materialId, actor, linkedAt, cancellationToken);

    public async Task UnlinkBomItemAsync(Guid bomItemId, CancellationToken cancellationToken, BomItem? expectedRow = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        if (expectedRow is not null)
            await MySqlPdmRepository.CheckReviewRowsAsync(connection, tx, expectedRow.ProjectId, [bomItemId], cancellationToken, expectedRows: [expectedRow]);
        var removed = await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM bom_material_link WHERE bom_item_id=@BomItemId",
            new { BomItemId = bomItemId }, tx, cancellationToken: cancellationToken));
        if (removed > 0) await QueueBomValidationAsync(connection, tx, [bomItemId], cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<MaterialCategory>> ListCategoriesAsync(bool includeHidden, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CategoryRow>(new CommandDefinition(
            CategorySelect + " WHERE (@IncludeHidden=1 OR mc.is_visible=1) ORDER BY mc.sort_order,mc.category_code",
            new { IncludeHidden = includeHidden }, cancellationToken: cancellationToken));
        return rows.Select(MapCategory).ToArray();
    }

    public async Task<MaterialCategory?> FindCategoryAsync(string categoryCode, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CategoryRow>(new CommandDefinition(
            CategorySelect + " WHERE mc.category_code=@CategoryCode",
            new { CategoryCode = categoryCode.Trim() }, cancellationToken: cancellationToken));
        return row is null ? null : MapCategory(row);
    }

    public async Task<MaterialCategory> SaveCategoryAsync(MaterialCategory category, long? expectedRowVersion, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            await using var tx = await connection.BeginTransactionAsync(cancellationToken);
            await FreezeLegacySyncScopeAsync(connection, tx, cancellationToken);
            if (expectedRowVersion is null)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO material_category(
                        category_code,category_name,parent_code,u9_category_id,pdm_kind,default_supply_mode,allow_create,is_visible,is_active,
                        number_prefix,sequence_length,counter_scope,sort_order,updated_by,updated_at,row_version)
                    VALUES(
                        @Code,@Name,@ParentCode,@U9CategoryId,@PdmKind,@DefaultSupplyMode,@AllowCreate,@IsVisible,@IsActive,
                        @NumberPrefix,@SequenceLength,@CounterScope,@SortOrder,@UpdatedBy,@UpdatedAt,1)
                    """, CategoryParameters(category), tx, cancellationToken: cancellationToken));
            }
            else
            {
                var affected = await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE material_category
                    SET category_name=@Name,parent_code=@ParentCode,u9_category_id=@U9CategoryId,pdm_kind=@PdmKind,
                        default_supply_mode=@DefaultSupplyMode,allow_create=@AllowCreate,is_visible=@IsVisible,is_active=@IsActive,
                        number_prefix=@NumberPrefix,sequence_length=@SequenceLength,counter_scope=@CounterScope,sort_order=@SortOrder,
                        updated_by=@UpdatedBy,updated_at=@UpdatedAt,row_version=row_version+1
                    WHERE category_code=@Code AND row_version=@ExpectedRowVersion
                    """, new
                    {
                        category.Code,
                        category.Name,
                        category.ParentCode,
                        category.U9CategoryId,
                        PdmKind = category.PdmKind?.ToString(),
                        DefaultSupplyMode = category.DefaultSupplyMode.ToString(),
                        category.AllowCreate,
                        category.IsVisible,
                        category.IsActive,
                        category.NumberPrefix,
                        category.SequenceLength,
                        category.CounterScope,
                        category.SortOrder,
                        category.UpdatedBy,
                        UpdatedAt = category.UpdatedAt.UtcDateTime,
                        ExpectedRowVersion = expectedRowVersion.Value
                    }, tx, cancellationToken: cancellationToken));
                if (affected != 1) throw new PdmConflictException("料品分类已被其他用户修改，请刷新后重试。");
            }
            var saved = await connection.QuerySingleAsync<CategoryRow>(new CommandDefinition(
                CategorySelect + " WHERE mc.category_code=@Code", new { category.Code }, tx, cancellationToken: cancellationToken));
            await tx.CommitAsync(cancellationToken);
            return MapCategory(saved);
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("料品分类编码或U9C分类ID已存在。");
        }
        catch (MySqlException exception) when (exception.Number == 1452)
        {
            throw new PdmRuleException("上级料品分类不存在。");
        }
    }

    public async Task<MaterialCategory> AdvanceCategoryCounterAsync(MaterialCategory category, long minimumValue, CancellationToken cancellationToken)
    {
        var maximum = checked((long)Math.Pow(10, category.SequenceLength) - 1);
        if (minimumValue < 0 || minimumValue > maximum)
            throw new PdmRuleException($"分类 {category.Code} 的流水必须在0到{maximum}之间。");
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO material_code_counter(u9_category_code,current_value,updated_at)
            VALUES(@CounterScope,@MinimumValue,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE current_value=GREATEST(current_value,VALUES(current_value)),updated_at=UTC_TIMESTAMP(6)
            """, new { category.CounterScope, MinimumValue = minimumValue }, cancellationToken: cancellationToken));
        return (await FindCategoryAsync(category.Code, cancellationToken))!;
    }

    public async Task<IReadOnlyList<MaterialCategoryRule>> ListCategoryRulesAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<CategoryRuleRow>(new CommandDefinition(
            "SELECT pdm_kind,u9_category_code,u9_category_name,default_supply_mode,is_enabled,updated_by,updated_at FROM material_category_rule ORDER BY u9_category_code",
            cancellationToken: cancellationToken));
        return rows.Select(MapRule).ToArray();
    }

    public async Task<MaterialCategoryRule?> FindCategoryRuleAsync(MaterialKind kind, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<CategoryRuleRow>(new CommandDefinition(
            "SELECT pdm_kind,u9_category_code,u9_category_name,default_supply_mode,is_enabled,updated_by,updated_at FROM material_category_rule WHERE pdm_kind=@PdmKind",
            new { PdmKind = kind.ToString() }, cancellationToken: cancellationToken));
        return row is null ? null : MapRule(row);
    }

    public async Task<MaterialCategoryRule> SaveCategoryRuleAsync(MaterialCategoryRule rule, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        try
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO material_category_rule(pdm_kind,u9_category_code,u9_category_name,default_supply_mode,is_enabled,updated_by,updated_at)
                VALUES(@PdmKind,@U9CategoryCode,@U9CategoryName,@DefaultSupplyMode,@IsEnabled,@UpdatedBy,@UpdatedAt)
                ON DUPLICATE KEY UPDATE u9_category_code=VALUES(u9_category_code),u9_category_name=VALUES(u9_category_name),
                    default_supply_mode=VALUES(default_supply_mode),is_enabled=VALUES(is_enabled),updated_by=VALUES(updated_by),updated_at=VALUES(updated_at)
                """, new
                {
                    PdmKind = rule.PdmKind.ToString(),
                    rule.U9CategoryCode,
                    rule.U9CategoryName,
                    DefaultSupplyMode = rule.DefaultSupplyMode.ToString(),
                    rule.IsEnabled,
                    rule.UpdatedBy,
                    UpdatedAt = rule.UpdatedAt.UtcDateTime
                }, cancellationToken: cancellationToken));
            return rule;
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            throw new PdmConflictException("U9C料品分类编码已映射到其他PLM分类。");
        }
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> ApproveAndEnqueueAsync(
        PdmMaterial material, long expectedRowVersion, string u9CategoryCode, MaterialSyncTask task, AuditEntry audit, CancellationToken cancellationToken, string? confirmedBrand = null)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET material_code=@MaterialCode,brand=@Brand,approval_status='Approved',approved_by=@Actor,approved_at=@OccurredAt,u9_category_code=@U9CategoryCode,
                    sync_status='PreviewReady',updated_by=@Actor,updated_at=@OccurredAt,row_version=row_version+1
                WHERE id=@MaterialId AND row_version=@ExpectedRowVersion AND approval_status='Draft'
                """, new
                {
                    MaterialId = material.Id,
                    material.MaterialCode,
                    material.Brand,
                    ExpectedRowVersion = expectedRowVersion,
                    U9CategoryCode = u9CategoryCode,
                    Actor = audit.Actor,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("物料主档已被批准或被其他用户修改，请刷新后重试。");
            if (confirmedBrand is not null) await MySqlMaterialBrandRepository.ConfirmApprovedAsync(connection, transaction, confirmedBrand, cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO u9_material_sync_task(
                    id,material_id,operation,status,correlation_id,payload_json,payload_sha256,attempt_count,next_attempt_at,last_error,
                    response_preview,u9_item_id,u9_item_code,created_at,updated_at,material_code_application_id)
                VALUES(@Id,@MaterialId,@Operation,@Status,@CorrelationId,@PayloadJson,@PayloadSha256,@AttemptCount,@NextAttemptAt,@LastError,
                    @ResponsePreview,@U9ItemId,@U9ItemCode,@CreatedAt,@UpdatedAt,@MaterialCodeApplicationId)
                """, TaskParameters(task), transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
                VALUES(@Id,@OccurredAt,@Actor,@Action,@EntityType,@EntityId,@DetailJson)
                """, new
                {
                    audit.Id,
                    OccurredAt = audit.OccurredAt.UtcDateTime,
                    audit.Actor,
                    audit.Action,
                    audit.EntityType,
                    audit.EntityId,
                    DetailJson = JsonSerializer.Serialize(new { detail = audit.Detail }, jsonOptions)
                }, transaction, cancellationToken: cancellationToken));
            var saved = (await FindMaterialAsync(connection, transaction, material.Id, cancellationToken))!;
            await transaction.CommitAsync(cancellationToken);
            return (saved, task);
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("PLM物料编码或相同内容的U9C同步任务已经存在。");
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<IReadOnlyList<MaterialSyncTask>> ListSyncTasksAsync(CancellationToken cancellationToken, bool includeCompletedBy = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var select = includeCompletedBy ? SyncTaskSelectWithCompletedBy : SyncTaskSelect;
        var rows = await connection.QueryAsync<SyncTaskRow>(new CommandDefinition(select + " ORDER BY created_at DESC", cancellationToken: cancellationToken));
        return rows.Select(MapTask).ToArray();
    }

    public async Task<MaterialSyncTask?> FindSyncTaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<SyncTaskRow>(new CommandDefinition(SyncTaskSelectWithCompletedBy + " WHERE id=@TaskId", new { TaskId = taskId }, cancellationToken: cancellationToken));
        return row is null ? null : MapTask(row);
    }

    public async Task<MaterialSyncTask> RetrySyncTaskAsync(
        Guid taskId,
        string payloadJson,
        string payloadSha256,
        DateTimeOffset retriedAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE u9_material_sync_task
            SET status='PreviewReady',payload_json=@PayloadJson,payload_sha256=@PayloadSha256,
                next_attempt_at=NULL,last_error=NULL,response_preview=NULL,updated_at=@RetriedAt
            WHERE id=@TaskId AND status IN ('PreviewReady','Failed','NeedsReview')
            """, new { TaskId = taskId, PayloadJson = payloadJson, PayloadSha256 = payloadSha256, RetriedAt = retriedAt.UtcDateTime }, cancellationToken: cancellationToken));
        if (affected != 1)
        {
            var existing = await FindSyncTaskAsync(taskId, cancellationToken);
            if (existing is null) throw new PdmNotFoundException("U9C同步任务不存在。");
            throw new PdmRuleException(existing.Status == MaterialSyncStatus.Superseded
                ? "料品已编辑，旧同步任务已废止，请使用最新请求。"
                : "当前状态的同步任务不能重试。");
        }
        return (await FindSyncTaskAsync(taskId, cancellationToken))!;
    }

    public async Task<MaterialSyncTask> ScheduleSyncTaskAsync(Guid taskId, DateTimeOffset dueAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var affected = await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE u9_material_sync_task SET next_attempt_at=@DueAt,updated_at=@DueAt WHERE id=@TaskId AND status='PreviewReady'",
            new { TaskId = taskId, DueAt = dueAt.UtcDateTime }, cancellationToken: cancellationToken));
        if (affected != 1)
        {
            var existing = await FindSyncTaskAsync(taskId, cancellationToken);
            if (existing is null) throw new PdmNotFoundException("U9C同步任务不存在。");
            throw new PdmRuleException("只有待执行的U9C同步任务才能进入后台队列。");
        }
        return (await FindSyncTaskAsync(taskId, cancellationToken))!;
    }

    public async Task<MaterialSyncBatch> CreateSyncBatchAsync(MaterialSyncBatch batch, CancellationToken cancellationToken,
        Guid? bomHeaderApplicationId = null, bool automatic = false)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var taskIds = batch.Items.Select(item => item.TaskId).ToArray();
            var tasks = (await connection.QueryAsync<(Guid Id, string Status)>(new CommandDefinition(
                "SELECT id,status FROM u9_material_sync_task WHERE id IN @TaskIds FOR UPDATE",
                new { TaskIds = taskIds }, transaction, cancellationToken: cancellationToken))).ToArray();
            if (tasks.Length != taskIds.Length)
                throw new PdmRuleException("部分U9C同步任务不存在，请刷新后重试。");
            if (tasks.Any(task => task.Status is not ("PreviewReady" or "Failed" or "NeedsReview")))
                throw new PdmRuleException("选中的任务状态已经变化，请刷新后重新选择待执行项。");
            var duplicate = await connection.QuerySingleAsync<int>(new CommandDefinition(
                """
                SELECT COUNT(*)
                FROM u9_material_sync_batch_item item
                INNER JOIN u9_material_sync_batch batch ON batch.id=item.batch_id
                WHERE item.task_id IN @TaskIds AND item.status IN ('Queued','Running')
                  AND batch.status IN ('Queued','Running')
                """, new { TaskIds = taskIds }, transaction, cancellationToken: cancellationToken));
            if (duplicate > 0) throw new PdmConflictException("选中的任务已存在于运行中的批次，请刷新后查看进度。");

            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO u9_material_sync_batch(
                    id,status,requested_by,requested_role,total_count,completed_count,succeeded_count,waiting_count,failed_count,
                    current_task_id,current_material_code,last_error,created_at,started_at,completed_at)
                VALUES(@Id,@Status,@RequestedBy,@RequestedRole,@TotalCount,@CompletedCount,@SucceededCount,@WaitingCount,@FailedCount,
                    @CurrentTaskId,@CurrentMaterialCode,@LastError,@CreatedAt,@StartedAt,@CompletedAt)
                """, BatchParameters(batch), transaction, cancellationToken: cancellationToken));
            foreach (var item in batch.Items)
            {
                await connection.ExecuteAsync(new CommandDefinition(
                    """
                    INSERT INTO u9_material_sync_batch_item(
                        id,batch_id,task_id,ordinal_no,status,message,started_at,completed_at,lease_expires_at)
                    VALUES(@Id,@BatchId,@TaskId,@Ordinal,@Status,@Message,@StartedAt,@CompletedAt,@LeaseExpiresAt)
                    """, BatchItemParameters(item), transaction, cancellationToken: cancellationToken));
            }
            if (bomHeaderApplicationId is Guid applicationId)
                await InsertAuditAsync(connection, transaction, new AuditEntry(Guid.NewGuid(), batch.CreatedAt, batch.RequestedBy,
                    BomHeaderSyncBatchAction, nameof(MaterialSyncBatch), batch.Id.ToString(), applicationId.ToString()), cancellationToken);
            else if (automatic)
                await InsertAuditAsync(connection, transaction, new AuditEntry(Guid.NewGuid(), batch.CreatedAt, batch.RequestedBy,
                    AutomaticSyncBatchAction, nameof(MaterialSyncBatch), batch.Id.ToString(), $"系统自动创建料品同步批次：{batch.TotalCount}项。"),
                    cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
        return (await FindSyncBatchAsync(batch.Id, cancellationToken))!;
    }

    private const string BomHeaderSyncBatchAction = "u9.material-sync.batch.bom-header";
    private const string AutomaticSyncBatchAction = "u9.material-sync.batch.auto-create";

    public async Task<MaterialSyncBatch?> FindSyncBatchAsync(Guid batchId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<SyncBatchRow>(new CommandDefinition(
            "SELECT * FROM u9_material_sync_batch WHERE id=@BatchId",
            new { BatchId = batchId }, cancellationToken: cancellationToken));
        if (row is null) return null;
        var items = await connection.QueryAsync<SyncBatchItemRow>(new CommandDefinition(
            "SELECT * FROM u9_material_sync_batch_item WHERE batch_id=@BatchId ORDER BY ordinal_no",
            new { BatchId = batchId }, cancellationToken: cancellationToken));
        return MapBatch(row, items);
    }

    public async Task<IReadOnlyList<MaterialSyncBatch>> ListRecentSyncBatchesAsync(string actor, int limit, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = (await connection.QueryAsync<SyncBatchRow>(new CommandDefinition(
            "SELECT * FROM u9_material_sync_batch WHERE requested_by=@Actor ORDER BY created_at DESC LIMIT @Limit",
            new { Actor = actor, Limit = Math.Clamp(limit, 1, 50) }, cancellationToken: cancellationToken))).ToArray();
        var results = new List<MaterialSyncBatch>(rows.Length);
        foreach (var row in rows)
        {
            var items = await connection.QueryAsync<SyncBatchItemRow>(new CommandDefinition(
                "SELECT * FROM u9_material_sync_batch_item WHERE batch_id=@BatchId ORDER BY ordinal_no",
                new { BatchId = row.Id }, cancellationToken: cancellationToken));
            results.Add(MapBatch(row, items));
        }
        return results;
    }

    public async Task<IReadOnlyList<MaterialSyncBatchItem>> ListSyncBatchItemsForTaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var rows = await connection.QueryAsync<SyncBatchItemRow>(new CommandDefinition(
            "SELECT * FROM u9_material_sync_batch_item WHERE task_id=@TaskId", new { TaskId = taskId },
            cancellationToken: cancellationToken));
        return rows.Select(MapBatchItem).ToArray();
    }

    public async Task<MaterialSyncBatchClaim?> ClaimNextSyncBatchItemAsync(
        DateTimeOffset now,
        DateTimeOffset leaseExpiresAt,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var item = await connection.QueryFirstOrDefaultAsync<SyncBatchItemRow>(new CommandDefinition(
                """
                SELECT item.*
                FROM u9_material_sync_batch_item item
                INNER JOIN u9_material_sync_batch batch ON batch.id=item.batch_id
                WHERE batch.status IN ('Queued','Running')
                  AND (item.status='Queued' OR (item.status='Running' AND item.lease_expires_at<=@Now))
                ORDER BY batch.created_at,item.ordinal_no
                LIMIT 1 FOR UPDATE
                """, new { Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            if (item is null)
            {
                await transaction.CommitAsync(cancellationToken);
                return null;
            }

            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_batch_item
                SET status='Running',started_at=COALESCE(started_at,@Now),completed_at=NULL,message=NULL,lease_expires_at=@LeaseExpiresAt
                WHERE id=@ItemId
                """, new { ItemId = item.Id, Now = now.UtcDateTime, LeaseExpiresAt = leaseExpiresAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_batch batch
                INNER JOIN u9_material_sync_task task ON task.id=@TaskId
                INNER JOIN material_master material ON material.id=task.material_id
                SET batch.status='Running',batch.started_at=COALESCE(batch.started_at,@Now),
                    batch.current_task_id=@TaskId,batch.current_material_code=material.material_code,batch.last_error=NULL
                WHERE batch.id=@BatchId
                """, new { item.BatchId, item.TaskId, Now = now.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            var batchRow = await connection.QuerySingleAsync<SyncBatchRow>(new CommandDefinition(
                "SELECT * FROM u9_material_sync_batch WHERE id=@BatchId",
                new { item.BatchId }, transaction, cancellationToken: cancellationToken));
            var claimedItem = await connection.QuerySingleAsync<SyncBatchItemRow>(new CommandDefinition(
                "SELECT * FROM u9_material_sync_batch_item WHERE id=@ItemId",
                new { ItemId = item.Id }, transaction, cancellationToken: cancellationToken));
            var allItems = await connection.QueryAsync<SyncBatchItemRow>(new CommandDefinition(
                "SELECT * FROM u9_material_sync_batch_item WHERE batch_id=@BatchId ORDER BY ordinal_no",
                new { item.BatchId }, transaction, cancellationToken: cancellationToken));
            var source = await connection.QuerySingleOrDefaultAsync<(string Action, string Detail)>(new CommandDefinition("""
                SELECT action_name, JSON_UNQUOTE(JSON_EXTRACT(detail_json,'$.detail')) FROM audit_entry
                WHERE entity_type=@EntityType AND entity_id=@EntityId AND action_name IN (@Header,@Automatic)
                ORDER BY action_name DESC LIMIT 1
                """, new { Header = BomHeaderSyncBatchAction, Automatic = AutomaticSyncBatchAction,
                    EntityType = nameof(MaterialSyncBatch), EntityId = item.BatchId.ToString() },
                transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return new MaterialSyncBatchClaim(MapBatch(batchRow, allItems), MapBatchItem(claimedItem),
                source.Action == BomHeaderSyncBatchAction ? Guid.Parse(source.Detail) : null,
                source.Action == AutomaticSyncBatchAction, item.Status == nameof(MaterialSyncBatchItemStatus.Running));
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<MaterialSyncBatch> CompleteSyncBatchItemAsync(
        Guid batchId,
        Guid itemId,
        MaterialSyncBatchItemStatus status,
        string? message,
        DateTimeOffset completedAt,
        CancellationToken cancellationToken)
    {
        if (status is not (MaterialSyncBatchItemStatus.Succeeded or MaterialSyncBatchItemStatus.Waiting or MaterialSyncBatchItemStatus.Failed))
            throw new ArgumentOutOfRangeException(nameof(status));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_batch_item
                SET status=@Status,message=@Message,completed_at=@CompletedAt,lease_expires_at=NULL
                WHERE id=@ItemId AND batch_id=@BatchId AND status='Running'
                """, new { ItemId = itemId, BatchId = batchId, Status = status.ToString(), Message = Truncate(message, 2000), CompletedAt = completedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("U9C批量同步明细状态已变化。");

            var counts = await connection.QuerySingleAsync<SyncBatchCountsRow>(new CommandDefinition(
                """
                SELECT COUNT(*) total_count,
                    SUM(status IN ('Succeeded','Waiting','Failed')) completed_count,
                    SUM(status='Succeeded') succeeded_count,
                    SUM(status='Waiting') waiting_count,
                    SUM(status='Failed') failed_count
                FROM u9_material_sync_batch_item WHERE batch_id=@BatchId
                """, new { BatchId = batchId }, transaction, cancellationToken: cancellationToken));
            var isComplete = counts.CompletedCount == counts.TotalCount;
            var batchStatus = !isComplete ? MaterialSyncBatchStatus.Running
                : counts.FailedCount == counts.TotalCount ? MaterialSyncBatchStatus.Failed
                : counts.FailedCount > 0 || counts.WaitingCount > 0 ? MaterialSyncBatchStatus.PartiallySucceeded
                : MaterialSyncBatchStatus.Succeeded;
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_batch
                SET status=@Status,completed_count=@CompletedCount,succeeded_count=@SucceededCount,
                    waiting_count=@WaitingCount,failed_count=@FailedCount,current_task_id=NULL,current_material_code=NULL,
                    last_error=@LastError,completed_at=@CompletedAt
                WHERE id=@BatchId
                """, new
                {
                    BatchId = batchId,
                    Status = batchStatus.ToString(),
                    counts.CompletedCount,
                    counts.SucceededCount,
                    counts.WaitingCount,
                    counts.FailedCount,
                    LastError = status == MaterialSyncBatchItemStatus.Failed ? Truncate(message, 2000) : null,
                    CompletedAt = isComplete ? completedAt.UtcDateTime : (DateTime?)null
                }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
        return (await FindSyncBatchAsync(batchId, cancellationToken))!;
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> ReassignMaterialCodeAndEnqueueAsync(
        PdmMaterial material,
        long expectedRowVersion,
        string previousMaterialCode,
        MaterialSyncTask previousTask,
        MaterialSyncTask replacementTask,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var materialAffected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET material_code=@MaterialCode,sync_status='PreviewReady',updated_by=@Actor,updated_at=@OccurredAt,row_version=row_version+1
                WHERE id=@MaterialId AND row_version=@ExpectedRowVersion AND material_code=@PreviousMaterialCode
                  AND approval_status='Approved' AND u9_sync_confirmed=0 AND is_archived=0
                """, new
                {
                    MaterialId = material.Id,
                    material.MaterialCode,
                    ExpectedRowVersion = expectedRowVersion,
                    PreviousMaterialCode = previousMaterialCode,
                    audit.Actor,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            if (materialAffected != 1)
                throw new PdmConflictException("料品状态或料号已经变化，不能自动换号。");

            var taskAffected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_task
                SET status='Superseded',next_attempt_at=NULL,last_error=@LastError,updated_at=@OccurredAt
                WHERE id=@TaskId AND material_id=@MaterialId AND status IN ('PreviewReady','Failed','NeedsReview')
                """, new
                {
                    TaskId = previousTask.Id,
                    MaterialId = material.Id,
                    LastError = $"U9C已占用料号 {previousMaterialCode}，已自动换号。",
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            if (taskAffected != 1)
                throw new PdmConflictException("原U9C同步任务状态已经变化，不能自动换号。");

            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_code_application
                SET material_code=@MaterialCode,row_version=row_version+1
                WHERE material_id=@MaterialId AND status='Approved'
                """, new { MaterialId = material.Id, material.MaterialCode }, transaction, cancellationToken: cancellationToken));
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO u9_material_sync_task(
                    id,material_id,operation,status,correlation_id,payload_json,payload_sha256,attempt_count,next_attempt_at,last_error,
                    response_preview,u9_item_id,u9_item_code,created_at,updated_at,material_code_application_id)
                VALUES(@Id,@MaterialId,@Operation,@Status,@CorrelationId,@PayloadJson,@PayloadSha256,@AttemptCount,@NextAttemptAt,@LastError,
                    @ResponsePreview,@U9ItemId,@U9ItemCode,@CreatedAt,@UpdatedAt,@MaterialCodeApplicationId)
                """, TaskParameters(replacementTask), transaction, cancellationToken: cancellationToken));
            await InsertAuditAsync(connection, transaction, audit, cancellationToken);
            var saved = (await FindMaterialAsync(connection, transaction, material.Id, cancellationToken))!;
            var row = await connection.QuerySingleAsync<SyncTaskRow>(new CommandDefinition(
                SyncTaskSelect + " WHERE id=@TaskId", new { TaskId = replacementTask.Id }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return (saved, MapTask(row));
        }
        catch (MySqlException exception) when (exception.Number == 1062)
        {
            await transaction.RollbackAsync(cancellationToken);
            throw new PdmConflictException("重新分配的PLM料号已经被占用，请重试。");
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<MaterialSyncTask> BeginSyncTaskAsync(Guid taskId, DateTimeOffset startedAt, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var materialId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
            "SELECT material_id FROM u9_material_sync_task WHERE id=@TaskId",
            new { TaskId = taskId }, cancellationToken: cancellationToken));
        if (materialId is null) throw new PdmNotFoundException("U9C同步任务不存在。");

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var materialAffected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET sync_status='Pending'
                WHERE id=@MaterialId AND sync_status<>'Pending'
                  AND ((approval_status='Approved' AND (is_archived=0 OR EXISTS(SELECT 1 FROM u9_material_sync_task WHERE id=@TaskId AND operation='Update' AND material_id=@MaterialId))) OR EXISTS(
                      SELECT 1 FROM u9_material_sync_task WHERE id=@TaskId AND operation='SetAvailability' AND material_id=@MaterialId))
                """, new { MaterialId = materialId.Value, TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            var taskAffected = materialAffected == 1
                ? await connection.ExecuteAsync(new CommandDefinition(
                    """
                    UPDATE u9_material_sync_task
                    SET status='Pending',attempt_count=attempt_count+1,next_attempt_at=NULL,last_error=NULL,updated_at=@StartedAt
                    WHERE id=@TaskId AND status IN ('PreviewReady','Failed','NeedsReview')
                    """, new { TaskId = taskId, StartedAt = startedAt.UtcDateTime }, transaction, cancellationToken: cancellationToken))
                : 0;
            if (materialAffected != 1 || taskAffected != 1)
            {
                await transaction.RollbackAsync(cancellationToken);
                var existing = await FindSyncTaskAsync(taskId, cancellationToken);
                if (existing is null) throw new PdmNotFoundException("U9C同步任务不存在。");
                throw new PdmRuleException(existing.Status switch
                {
                    MaterialSyncStatus.Succeeded => "已成功的同步任务不能重复执行。",
                    MaterialSyncStatus.Superseded => "料品已编辑，旧同步任务已废止，请使用最新请求。",
                    _ => "U9C同步任务正在执行。"
                });
            }
            await transaction.CommitAsync(cancellationToken);
        }
        catch
        {
            if (transaction.Connection is not null) await transaction.RollbackAsync(cancellationToken);
            throw;
        }
        return (await FindSyncTaskAsync(taskId, cancellationToken))!;
    }

    public async Task<(PdmMaterial Material, MaterialSyncTask Task)> CompleteSyncTaskAsync(
        Guid taskId,
        string? u9ItemId,
        string u9ItemCode,
        string responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var materialId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT material_id FROM u9_material_sync_task WHERE id=@TaskId",
                new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            if (materialId is null) throw new PdmNotFoundException("U9C同步任务不存在。");
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_task
                SET status='Succeeded',last_error=NULL,response_preview=@ResponsePreview,u9_item_id=@U9ItemId,
                    u9_item_code=@U9ItemCode,updated_at=@OccurredAt
                WHERE id=@TaskId AND status='Pending'
                """, new
                {
                    TaskId = taskId,
                    ResponsePreview = responsePreview,
                    U9ItemId = u9ItemId,
                    U9ItemCode = u9ItemCode,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("U9C同步任务状态已变化，请刷新后重试。");
            var availabilityTask = await connection.QuerySingleAsync<SyncTaskRow>(new CommandDefinition(
                SyncTaskSelect + " WHERE id=@TaskId", new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            var availability = availabilityTask.Operation == nameof(MaterialSyncOperation.SetAvailability);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET u9_item_id=@U9ItemId,u9_item_code=@U9ItemCode,u9_sync_confirmed=1,sync_status='Succeeded',updated_by=@Actor,
                    updated_at=@OccurredAt,row_version=row_version+1,last_u9_synced_at=@OccurredAt,
                    u9_is_effective=IF(@Availability=1,@Enabled,u9_is_effective)
                WHERE id=@MaterialId
                """, new
                {
                    MaterialId = materialId.Value,
                    U9ItemId = u9ItemId,
                    U9ItemCode = u9ItemCode,
                    Availability = availability,
                    Enabled = availability ? U9MaterialIntegrationService.AvailabilityState(MapTask(availabilityTask)) : (bool?)null,
                    audit.Actor,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            await InsertAuditAsync(connection, transaction, audit, cancellationToken);
            var material = (await FindMaterialAsync(connection, transaction, materialId.Value, cancellationToken))!;
            var row = await connection.QuerySingleAsync<SyncTaskRow>(new CommandDefinition(
                SyncTaskSelect + " WHERE id=@TaskId", new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return (material, MapTask(row) with { CompletedBy = audit.Actor });
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<MaterialSyncTask> FailSyncTaskAsync(
        Guid taskId,
        MaterialSyncStatus status,
        string error,
        string? responsePreview,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        if (status is not (MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview))
            throw new ArgumentOutOfRangeException(nameof(status));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            var materialId = await connection.QuerySingleOrDefaultAsync<Guid?>(new CommandDefinition(
                "SELECT material_id FROM u9_material_sync_task WHERE id=@TaskId",
                new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            if (materialId is null) throw new PdmNotFoundException("U9C同步任务不存在。");
            var affected = await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE u9_material_sync_task
                SET status=@Status,last_error=@Error,response_preview=@ResponsePreview,updated_at=@OccurredAt
                WHERE id=@TaskId AND status IN ('Pending','PreviewReady')
                """, new
                {
                    TaskId = taskId,
                    Status = status.ToString(),
                    Error = error,
                    ResponsePreview = responsePreview,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            if (affected != 1) throw new PdmConflictException("U9C同步任务状态已变化，请刷新后重试。");
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE material_master
                SET sync_status=@Status,updated_by=@Actor,updated_at=@OccurredAt,row_version=row_version+1
                WHERE id=@MaterialId
                """, new
                {
                    MaterialId = materialId.Value,
                    Status = status.ToString(),
                    audit.Actor,
                    OccurredAt = audit.OccurredAt.UtcDateTime
                }, transaction, cancellationToken: cancellationToken));
            await InsertAuditAsync(connection, transaction, audit, cancellationToken);
            var row = await connection.QuerySingleAsync<SyncTaskRow>(new CommandDefinition(
                SyncTaskSelect + " WHERE id=@TaskId", new { TaskId = taskId }, transaction, cancellationToken: cancellationToken));
            await transaction.CommitAsync(cancellationToken);
            return MapTask(row);
        }
        catch
        {
            await transaction.RollbackAsync(cancellationToken);
            throw;
        }
    }

    public async Task<U9MaterialFullSyncRun?> GetLatestU9MaterialFullSyncRunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenSyncAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<FullSyncRunRow>(new CommandDefinition(
            "SELECT * FROM u9_material_full_sync_run ORDER BY started_at DESC LIMIT 1",
            cancellationToken: cancellationToken));
        return row is null ? null : MapFullSyncRun(row);
    }

    public async Task<U9MaterialFullSyncRun> SaveU9MaterialFullSyncRunAsync(U9MaterialFullSyncRun run, CancellationToken cancellationToken,
        IReadOnlyList<U9MissingCheck>? missing = null)
    {
        await using var connection = await OpenSyncAsync(cancellationToken);
        await using var tx = missing is { Count: > 0 } && run.Status == U9MaterialFullSyncStatus.Succeeded && run.SkippedCount == 0
            ? await connection.BeginTransactionAsync(cancellationToken) : null;
        if (tx != null)
        {
            var counts = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
            foreach (var check in missing!)
                counts[check.Category] = await RecordMissingAsync(connection, tx, check.Category, check.Since,
                    run.CompletedAt!.Value, check.Codes, cancellationToken);
            run = run with { CategoryResults = run.CategoryResults.Select(c => c with
                { ConflictCount = c.ConflictCount + counts.GetValueOrDefault(c.CategoryCode) }).ToArray() };
        }
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO u9_material_full_sync_run(
                id,trigger_kind,status,category_codes_json,category_results_json,category_count,
                completed_category_count,discovered_count,created_count,refreshed_count,skipped_count,
                failed_category_count,last_error,started_at,completed_at,progress_json)
            VALUES(
                @Id,@TriggerKind,@Status,@CategoryCodesJson,@CategoryResultsJson,@CategoryCount,
                @CompletedCategoryCount,@DiscoveredCount,@CreatedCount,@RefreshedCount,@SkippedCount,
                @FailedCategoryCount,@LastError,@StartedAt,@CompletedAt,@ProgressJson)
            ON DUPLICATE KEY UPDATE
                status=VALUES(status),progress_json=VALUES(progress_json),category_codes_json=VALUES(category_codes_json),
                category_results_json=VALUES(category_results_json),category_count=VALUES(category_count),
                completed_category_count=VALUES(completed_category_count),discovered_count=VALUES(discovered_count),
                created_count=VALUES(created_count),refreshed_count=VALUES(refreshed_count),
                skipped_count=VALUES(skipped_count),failed_category_count=VALUES(failed_category_count),
                last_error=VALUES(last_error),completed_at=VALUES(completed_at)
            """, new
            {
                Id = run.Id.ToString("D"),
                run.TriggerKind,
                Status = run.Status.ToString(),
                CategoryCodesJson = JsonSerializer.Serialize(run.CategoryCodes, jsonOptions),
                CategoryResultsJson = JsonSerializer.Serialize(run.CategoryResults, jsonOptions),
                ProgressJson = run.Progress is null ? null : JsonSerializer.Serialize(run.Progress, jsonOptions),
                run.CategoryCount,
                run.CompletedCategoryCount,
                run.DiscoveredCount,
                run.CreatedCount,
                run.RefreshedCount,
                run.SkippedCount,
                run.FailedCategoryCount,
                run.LastError,
                StartedAt = run.StartedAt.UtcDateTime,
                CompletedAt = run.CompletedAt?.UtcDateTime
            }, tx, cancellationToken: cancellationToken));
        if (tx != null) await tx.CommitAsync(cancellationToken);
        return run;
    }

    public async Task<U9MaterialIntegrationConfiguration> GetIntegrationConfigurationAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadIntegrationConfigurationAsync(connection, null, cancellationToken);
    }

    internal static async Task<U9MaterialIntegrationConfiguration> ReadIntegrationConfigurationAsync(
        MySqlConnection connection, MySqlTransaction? transaction, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleAsync<IntegrationRow>(new CommandDefinition(
            """
            SELECT base_url,enterprise_code,organization_code,user_code,client_id,client_secret_ciphertext,
                   item_create_path,item_query_path,item_modify_path,item_delete_path,unit_code_mapping_json,
                   customer_query_path,bom_create_path,bom_query_path,bom_modify_path,bom_delete_path,
                   bom_batch_unapprove_path,bom_bip_query_page_path,
                   write_enabled,updated_by,updated_at
            FROM u9_material_integration_setting WHERE id=1
            """ + (transaction is null ? "" : " FOR SHARE"), transaction: transaction, cancellationToken: cancellationToken));
        return MapConfiguration(row);
    }

    public async Task<U9MaterialIntegrationConfiguration> SaveIntegrationConfigurationAsync(U9MaterialIntegrationConfiguration configuration, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE u9_material_integration_setting
            SET base_url=@BaseUrl,enterprise_code=@EnterpriseCode,organization_code=@OrganizationCode,user_code=@UserCode,
                client_id=@ClientId,client_secret_ciphertext=@ClientSecretCiphertext,item_create_path=@ItemCreatePath,
                item_query_path=@ItemQueryPath,item_modify_path=@ItemModifyPath,item_delete_path=@ItemDeletePath,
                customer_query_path=@CustomerQueryPath,bom_create_path=@BomCreatePath,bom_query_path=@BomQueryPath,
                bom_modify_path=@BomModifyPath,bom_delete_path=@BomDeletePath,
                bom_batch_unapprove_path=@BomBatchUnapprovePath,bom_bip_query_page_path=@BomBipQueryPagePath,
                unit_code_mapping_json=@UnitCodeMappingJson,write_enabled=@WriteEnabled,updated_by=@UpdatedBy,updated_at=@UpdatedAt
            WHERE id=1
            """, new
            {
                configuration.BaseUrl,
                configuration.EnterpriseCode,
                configuration.OrganizationCode,
                configuration.UserCode,
                configuration.ClientId,
                configuration.ClientSecretCiphertext,
                configuration.ItemCreatePath,
                configuration.ItemQueryPath,
                configuration.ItemModifyPath,
                configuration.ItemDeletePath,
                configuration.CustomerQueryPath,
                configuration.BomCreatePath,
                configuration.BomQueryPath,
                configuration.BomModifyPath,
                configuration.BomDeletePath,
                configuration.BomBatchUnapprovePath,
                configuration.BomBipQueryPagePath,
                UnitCodeMappingJson = JsonSerializer.Serialize(configuration.UnitCodeMappings ?? new Dictionary<string, string>(), jsonOptions),
                configuration.WriteEnabled,
                configuration.UpdatedBy,
                UpdatedAt = configuration.UpdatedAt?.UtcDateTime
            }, cancellationToken: cancellationToken));
        return configuration;
    }

    private async Task<MySqlConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new MySqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private async Task InsertAuditAsync(
        MySqlConnection connection,
        MySqlTransaction transaction,
        AuditEntry audit,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO audit_entry(id,occurred_at,actor,action_name,entity_type,entity_id,detail_json)
            VALUES(@Id,@OccurredAt,@Actor,@Action,@EntityType,@EntityId,@DetailJson)
            """, new
            {
                audit.Id,
                OccurredAt = audit.OccurredAt.UtcDateTime,
                audit.Actor,
                audit.Action,
                audit.EntityType,
                audit.EntityId,
                DetailJson = JsonSerializer.Serialize(new { detail = audit.Detail }, jsonOptions)
            }, transaction, cancellationToken: cancellationToken));
    }

    private static async Task<PdmMaterial?> FindMaterialAsync(MySqlConnection connection, MySqlTransaction? transaction, Guid materialId, CancellationToken cancellationToken)
    {
        var row = await connection.QuerySingleOrDefaultAsync<MaterialRow>(new CommandDefinition(
            MaterialSelect + " WHERE id=@MaterialId", new { MaterialId = materialId }, transaction, cancellationToken: cancellationToken));
        return row is null ? null : MapMaterial(row);
    }

    private static object MaterialParameters(PdmMaterial material) => new
    {
        material.Id,
        material.MaterialCode,
        material.Name,
        MaterialKind = material.Kind.ToString(),
        SupplyMode = material.SupplyMode.ToString(),
        material.UnitCode,
        material.Specification,
        material.Material,
        material.Remark,
        material.Brand,
        material.SurfaceTreatment,
        material.PurchaseLink,
        material.SelectionAdvice,
        material.ReferencePrice,
        material.Model3DLink,
        material.DocumentLink,
        material.IsRecommended,
        material.Weight,
        material.WeightUnit,
        material.SourceBomItemId,
        ApprovalStatus = material.ApprovalStatus.ToString(),
        material.ApprovedBy,
        ApprovedAt = material.ApprovedAt?.UtcDateTime,
        material.U9CategoryCode,
        material.U9ItemId,
        material.U9ItemCode,
        material.U9SyncConfirmed,
        SourceSystem = material.SourceSystem.ToString(),
        MasterOwner = material.MasterOwner.ToString(),
        LastU9SyncedAt = material.LastU9SyncedAt?.UtcDateTime,
        SyncStatus = material.SyncStatus.ToString(),
        material.CreatedBy,
        CreatedAt = material.CreatedAt.UtcDateTime,
        material.UpdatedBy,
        UpdatedAt = material.UpdatedAt.UtcDateTime,
        material.RowVersion,
        material.CategoryCode,
        material.IsArchived,
        material.ArchivedBy,
        ArchivedAt = material.ArchivedAt?.UtcDateTime
    };

    private static object CategoryParameters(MaterialCategory category) => new
    {
        category.Code,
        category.Name,
        category.ParentCode,
        category.U9CategoryId,
        PdmKind = category.PdmKind?.ToString(),
        DefaultSupplyMode = category.DefaultSupplyMode.ToString(),
        category.AllowCreate,
        category.IsVisible,
        category.IsActive,
        category.NumberPrefix,
        category.SequenceLength,
        category.CounterScope,
        category.SortOrder,
        category.UpdatedBy,
        UpdatedAt = category.UpdatedAt.UtcDateTime
    };

    private static object TaskParameters(MaterialSyncTask task) => new
    {
        task.Id,
        task.MaterialId,
        task.MaterialCodeApplicationId,
        Operation = task.Operation.ToString(),
        Status = task.Status.ToString(),
        task.CorrelationId,
        task.PayloadJson,
        task.PayloadSha256,
        task.AttemptCount,
        NextAttemptAt = task.NextAttemptAt?.UtcDateTime,
        task.LastError,
        task.ResponsePreview,
        task.U9ItemId,
        task.U9ItemCode,
        CreatedAt = task.CreatedAt.UtcDateTime,
        UpdatedAt = task.UpdatedAt.UtcDateTime
    };

    private static object BatchParameters(MaterialSyncBatch batch) => new
    {
        batch.Id,
        Status = batch.Status.ToString(),
        batch.RequestedBy,
        RequestedRole = batch.RequestedRole.ToString(),
        batch.TotalCount,
        batch.CompletedCount,
        batch.SucceededCount,
        batch.WaitingCount,
        batch.FailedCount,
        batch.CurrentTaskId,
        batch.CurrentMaterialCode,
        batch.LastError,
        CreatedAt = batch.CreatedAt.UtcDateTime,
        StartedAt = batch.StartedAt?.UtcDateTime,
        CompletedAt = batch.CompletedAt?.UtcDateTime
    };

    private static object BatchItemParameters(MaterialSyncBatchItem item) => new
    {
        item.Id,
        item.BatchId,
        item.TaskId,
        item.Ordinal,
        Status = item.Status.ToString(),
        item.Message,
        StartedAt = item.StartedAt?.UtcDateTime,
        CompletedAt = item.CompletedAt?.UtcDateTime,
        LeaseExpiresAt = item.LeaseExpiresAt?.UtcDateTime
    };

    private static string? Truncate(string? value, int maximumLength) =>
        string.IsNullOrEmpty(value) || value.Length <= maximumLength ? value : value[..maximumLength];

    private static PdmMaterial MapMaterial(MaterialRow row) => new(
        row.Id, row.MaterialCode, row.Name, Enum.Parse<MaterialKind>(row.MaterialKind), Enum.Parse<MaterialSupplyMode>(row.SupplyMode),
        row.UnitCode, row.Specification, row.Material, row.Remark, row.Brand, row.SurfaceTreatment, row.Weight, row.WeightUnit,
        row.SourceBomItemId, Enum.Parse<MaterialApprovalStatus>(row.ApprovalStatus), row.ApprovedBy, Utc(row.ApprovedAt),
        row.U9CategoryCode, row.U9ItemId, row.U9ItemCode, Enum.Parse<MaterialSyncStatus>(row.SyncStatus), row.CreatedBy, Utc(row.CreatedAt)!.Value,
        row.UpdatedBy, Utc(row.UpdatedAt)!.Value, row.RowVersion, row.CategoryCode, row.IsArchived, row.ArchivedBy, Utc(row.ArchivedAt),
        row.U9SyncConfirmed, Enum.Parse<MaterialDataSource>(row.SourceSystem), Enum.Parse<MaterialMasterOwner>(row.MasterOwner), Utc(row.LastU9SyncedAt),
        row.PurchaseLink, row.ReferenceCount, row.SelectionAdvice, row.ReferencePrice, row.Model3DLink, row.DocumentLink, row.IsRecommended, row.CoverImageAttachmentId)
        {
            DisplayBrand = row.DisplayBrand,
            Model3DAttachmentCount = row.Model3DAttachmentCount,
            DocumentAttachmentCount = row.DocumentAttachmentCount,
            Drawing2DAttachmentCount = row.Drawing2DAttachmentCount,
            EnabledDrawing2DVersion = row.EnabledDrawing2DVersion,
            EnabledModel3DVersion = row.EnabledModel3DVersion,
            U9ReconciliationMessage = row.U9ReconciliationMessage,
            U9ReconciledAt = Utc(row.U9ReconciledAt),
            U9IsEffective = row.U9IsEffective
        };

    private static MaterialAttachment MapMaterialAttachment(MaterialAttachmentRow row) => new(
        row.Id, row.MaterialId, Enum.Parse<MaterialAttachmentKind>(row.AttachmentKind), row.OriginalFileName,
        row.StorageRoot, row.StorageRelativePath, row.FileLength, row.Sha256, row.UploadedBy, Utc(row.UploadedAt)!.Value)
        { VersionNumber = row.VersionNumber, IsEnabled = row.IsEnabled, IsRemoved = row.IsRemoved, EnabledBy = row.EnabledBy, EnabledAt = Utc(row.EnabledAt) };

    private static MaterialCategory MapCategory(CategoryRow row) => new(
        row.CategoryCode,
        row.CategoryName,
        row.ParentCode,
        row.U9CategoryId,
        string.IsNullOrWhiteSpace(row.PdmKind) ? null : Enum.Parse<MaterialKind>(row.PdmKind),
        Enum.Parse<MaterialSupplyMode>(row.DefaultSupplyMode),
        row.AllowCreate,
        row.IsVisible,
        row.IsActive,
        row.NumberPrefix,
        row.SequenceLength,
        row.CounterScope,
        row.SortOrder,
        row.UpdatedBy,
        Utc(row.UpdatedAt)!.Value,
        row.RowVersion,
        row.CurrentSequence);

    private static MaterialCategoryRule MapRule(CategoryRuleRow row) => new(
        Enum.Parse<MaterialKind>(row.PdmKind), row.U9CategoryCode, row.U9CategoryName, Enum.Parse<MaterialSupplyMode>(row.DefaultSupplyMode),
        row.IsEnabled, row.UpdatedBy, Utc(row.UpdatedAt)!.Value);

    private static MaterialSyncTask MapTask(SyncTaskRow row) => new(
        row.Id, row.MaterialId, Enum.Parse<MaterialSyncOperation>(row.Operation), Enum.Parse<MaterialSyncStatus>(row.Status), row.CorrelationId,
        row.PayloadJson, row.PayloadSha256, row.AttemptCount, Utc(row.NextAttemptAt), row.LastError, row.ResponsePreview, row.U9ItemId, row.U9ItemCode,
        Utc(row.CreatedAt)!.Value, Utc(row.UpdatedAt)!.Value)
        {
            MaterialCode = row.MaterialCode,
            MaterialKind = row.MaterialKind is null ? null : Enum.Parse<MaterialKind>(row.MaterialKind),
            MaterialName = row.MaterialName,
            Specification = row.Specification,
            Brand = row.Brand,
            Remark = row.Remark,
            CategoryCode = row.CategoryCode,
            ProjectId = row.ProjectId,
            ProjectCode = row.ProjectCode,
            ProjectName = row.ProjectName,
            BomHeaderKind = string.IsNullOrWhiteSpace(row.BomHeaderKind) ? null : Enum.Parse<ProjectBomHeaderKind>(row.BomHeaderKind),
            RequestedBy = row.RequestedBy,
            RequestedAt = Utc(row.RequestedAt),
            CompletedBy = row.CompletedBy,
            MaterialCodeApplicationId = row.MaterialCodeApplicationId
        };

    private static MaterialSyncBatch MapBatch(SyncBatchRow row, IEnumerable<SyncBatchItemRow> items) => new(
        row.Id,
        Enum.Parse<MaterialSyncBatchStatus>(row.Status),
        row.RequestedBy,
        Enum.Parse<UserRole>(row.RequestedRole),
        row.TotalCount,
        row.CompletedCount,
        row.SucceededCount,
        row.WaitingCount,
        row.FailedCount,
        row.CurrentTaskId,
        row.CurrentMaterialCode,
        row.LastError,
        Utc(row.CreatedAt)!.Value,
        Utc(row.StartedAt),
        Utc(row.CompletedAt),
        items.Select(MapBatchItem).ToArray());

    private static MaterialSyncBatchItem MapBatchItem(SyncBatchItemRow row) => new(
        row.Id,
        row.BatchId,
        row.TaskId,
        row.OrdinalNo,
        Enum.Parse<MaterialSyncBatchItemStatus>(row.Status),
        row.Message,
        Utc(row.StartedAt),
        Utc(row.CompletedAt),
        Utc(row.LeaseExpiresAt));

    private static MaterialCodeApplication MapMaterialCodeApplication(
        MaterialCodeApplicationRow row,
        IReadOnlyDictionary<Guid, ApplicationWorkflowAudit> workflowStates,
        IReadOnlySet<string> completedBomCodes)
    {
        var snapshot = row.RequestSnapshot is null ? null : JsonSerializer.Deserialize<MaterialCodeRequestSnapshot>(row.RequestSnapshot, jsonOptions);
        workflowStates.TryGetValue(row.Id, out var workflow);
        var workflowState = Enum.TryParse<MaterialCodeWorkflowState>(workflow?.State, true, out var recordedState)
            ? recordedState
            : MaterialCodeWorkflowState.PendingApproval;
        MaterialSyncStatus? taskStatus = string.IsNullOrWhiteSpace(row.SyncStatus) ? null : Enum.Parse<MaterialSyncStatus>(row.SyncStatus);
        var state = Enum.Parse<MaterialCodeApplicationStatus>(row.Status) switch
        {
            MaterialCodeApplicationStatus.Pending => MaterialCodeWorkflowState.PendingApproval,
            MaterialCodeApplicationStatus.Rejected => MaterialCodeWorkflowState.Rejected,
            MaterialCodeApplicationStatus.Withdrawn => MaterialCodeWorkflowState.Withdrawn,
            _ when workflowState == MaterialCodeWorkflowState.Completed => MaterialCodeWorkflowState.Completed,
            _ when !row.U9SyncConfirmed => taskStatus is MaterialSyncStatus.Failed or MaterialSyncStatus.NeedsReview
                ? MaterialCodeWorkflowState.MaterialSyncFailed
                : MaterialCodeWorkflowState.PendingMaterialSync,
            _ when string.IsNullOrWhiteSpace(row.BomHeaderKind) => MaterialCodeWorkflowState.Completed,
            _ when workflowState is MaterialCodeWorkflowState.PendingBomSync or MaterialCodeWorkflowState.BomSyncFailed => workflowState,
            _ when completedBomCodes.Contains($"{row.MaterialCode ?? row.RequestedMaterialCode}/A1") => MaterialCodeWorkflowState.Completed,
            _ => MaterialCodeWorkflowState.PendingBomSync
        };
        return new(
        row.Id, row.ProjectId, row.BomItemId, Enum.Parse<MaterialCodeApplicationStatus>(row.Status), row.RequestedBy,
        Utc(row.RequestedAt)!.Value, row.DecidedBy, Utc(row.DecidedAt), row.DecisionComment, row.MaterialId, row.MaterialCode, row.RowVersion,
        string.IsNullOrWhiteSpace(row.BomHeaderKind) ? null : Enum.Parse<ProjectBomHeaderKind>(row.BomHeaderKind))
        {
            ApprovalWorkflow = string.IsNullOrWhiteSpace(row.ApprovalWorkflowJson) ? null : JsonSerializer.Deserialize<MaterialCodeApprovalSnapshot>(row.ApprovalWorkflowJson, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            CompanyId = row.CompanyId,
            RequestSnapshot = snapshot,
            BomItemName = snapshot?.Name ?? row.BomItemName,
            ApplicationName = snapshot?.Name ?? row.ApplicationName,
            ProjectCode = row.ProjectCode,
            ProjectName = row.ProjectName,
            CategoryCode = row.CategoryCode,
            RequestedMaterialCode = row.RequestedMaterialCode,
            Specification = snapshot is null ? row.Specification : snapshot.Specification,
            Brand = snapshot is null ? row.Brand : snapshot.Brand,
            Remark = snapshot is null ? row.Remark : snapshot.Remark,
            WorkflowState = state,
            SyncTaskId = row.SyncTaskId,
            SyncStatus = taskStatus,
            SyncError = row.SyncError,
            WorkflowMessage = workflow?.Detail ?? row.SyncError
        };
    }

    private static async Task<ApplicationWorkflowContext> LoadApplicationWorkflowAsync(
        MySqlConnection connection,
        IReadOnlyList<MaterialCodeApplicationRow> applications,
        CancellationToken cancellationToken)
    {
        if (applications.Count == 0) return new(new Dictionary<Guid, ApplicationWorkflowAudit>(), new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        var applicationIds = applications.Select(row => row.Id.ToString()).ToArray();
        var bomCodes = applications.Where(row => row.BomHeaderKind is not null)
            .Select(row => $"{row.MaterialCode ?? row.RequestedMaterialCode}/A1").Distinct().ToArray();
        var auditRows = await connection.QueryAsync<ApplicationWorkflowAuditRow>(new CommandDefinition(
            """
            SELECT entity_id,action_name,
                   JSON_UNQUOTE(JSON_EXTRACT(detail_json,'$.detail')) detail,
                   occurred_at
            FROM audit_entry
            WHERE action_name LIKE 'material-code.application.workflow.%'
              AND entity_id IN @ApplicationIds
            ORDER BY occurred_at DESC
            """, new { ApplicationIds = applicationIds }, cancellationToken: cancellationToken));
        var states = new Dictionary<Guid, ApplicationWorkflowAudit>();
        foreach (var row in auditRows)
        {
            if (!Guid.TryParse(row.EntityId, out var applicationId) || states.ContainsKey(applicationId)) continue;
            states[applicationId] = new(row.ActionName[(row.ActionName.LastIndexOf('.') + 1)..], row.Detail);
        }
        var completedBomCodes = bomCodes.Length == 0 ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT DISTINCT entity_id FROM audit_entry WHERE action_name IN ('u9.bom.create','u9.bom.modify') AND entity_id IN @BomCodes",
                new { BomCodes = bomCodes }, cancellationToken: cancellationToken))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return new(states, completedBomCodes);
    }

    private static U9MaterialIntegrationConfiguration MapConfiguration(IntegrationRow row) => new(
        row.BaseUrl, row.EnterpriseCode, row.OrganizationCode, row.UserCode, row.ClientId, row.ClientSecretCiphertext,
        row.ItemCreatePath, row.ItemQueryPath, row.WriteEnabled, row.UpdatedBy, Utc(row.UpdatedAt), row.ItemModifyPath, row.ItemDeletePath,
        DeserializeUnitCodeMappings(row.UnitCodeMappingJson), row.CustomerQueryPath, row.BomCreatePath, row.BomQueryPath,
        row.BomModifyPath, row.BomDeletePath, row.BomBatchUnapprovePath, row.BomBipQueryPagePath);

    private U9MaterialFullSyncRun MapFullSyncRun(FullSyncRunRow row) => new(
        Guid.Parse(row.Id),
        row.TriggerKind,
        Enum.Parse<U9MaterialFullSyncStatus>(row.Status),
        JsonSerializer.Deserialize<string[]>(row.CategoryCodesJson, jsonOptions) ?? [],
        JsonSerializer.Deserialize<U9MaterialFullSyncCategoryResult[]>(row.CategoryResultsJson, jsonOptions) ?? [],
        row.CategoryCount,
        row.CompletedCategoryCount,
        row.DiscoveredCount,
        row.CreatedCount,
        row.RefreshedCount,
        row.SkippedCount,
        row.FailedCategoryCount,
        row.LastError,
        Utc(row.StartedAt)!.Value,
        Utc(row.CompletedAt),
        row.ProgressJson is null ? null : JsonSerializer.Deserialize<U9MaterialSyncProgress>(row.ProgressJson, jsonOptions));

    private static IReadOnlyDictionary<string, string> DeserializeUnitCodeMappings(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new Dictionary<string, string>();
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    private static DateTimeOffset? Utc(DateTime? value) => value is null ? null : new DateTimeOffset(DateTime.SpecifyKind(value.Value, DateTimeKind.Utc));

    private const string MaterialSelect = """
        SELECT id,material_code,name,material_kind,supply_mode,unit_code,specification,material,remark,brand,surface_treatment,purchase_link,selection_advice,reference_price,model_3d_link,document_link,is_recommended,cover_image_attachment_id,
               weight,weight_unit,source_bom_item_id,approval_status,approved_by,approved_at,u9_category_code,u9_item_id,u9_item_code,u9_sync_confirmed,
               source_system,master_owner,last_u9_synced_at,sync_status,created_by,created_at,updated_by,updated_at,row_version,category_code,is_archived,archived_by,archived_at,
               u9_reconciliation_message,u9_reconciled_at,u9_is_effective,
                (SELECT b.name FROM material_brand_alias a JOIN material_brand b ON b.id=a.brand_id
                 WHERE a.alias_key=UPPER(TRIM(material_master.brand)) COLLATE utf8mb4_0900_bin) AS display_brand,
                (SELECT COUNT(*) FROM bom_material_link AS material_link WHERE material_link.material_id=material_master.id)
                    + CASE WHEN source_bom_item_id IS NULL THEN 0 ELSE 1 END AS reference_count,
                (SELECT COUNT(*) FROM material_attachment AS attachment WHERE attachment.material_id=material_master.id AND attachment.attachment_kind='Model3D') AS model3d_attachment_count,
                (SELECT COUNT(*) FROM material_attachment AS attachment WHERE attachment.material_id=material_master.id AND attachment.attachment_kind='Document' AND attachment.is_removed=0) AS document_attachment_count,
                (SELECT COUNT(*) FROM material_attachment AS attachment WHERE attachment.material_id=material_master.id AND attachment.attachment_kind='Drawing2D') AS drawing2d_attachment_count,
                (SELECT MAX(version_number) FROM material_attachment WHERE material_id=material_master.id AND attachment_kind='Drawing2D' AND is_enabled=1) AS enabled_drawing2d_version,
                (SELECT MAX(version_number) FROM material_attachment WHERE material_id=material_master.id AND attachment_kind='Model3D' AND is_enabled=1) AS enabled_model3d_version
        FROM material_master
        """;

    private const string MaterialAttachmentSelect = """
        SELECT id,material_id,attachment_kind,original_file_name,storage_root,storage_relative_path,file_length,sha256,uploaded_by,uploaded_at,version_number,is_enabled,is_removed,enabled_by,enabled_at
        FROM material_attachment
        """;

    private const string CategorySelect = """
        SELECT mc.category_code,mc.category_name,mc.parent_code,mc.u9_category_id,mc.pdm_kind,mc.default_supply_mode,
               mc.allow_create,mc.is_visible,mc.is_active,mc.number_prefix,mc.sequence_length,mc.counter_scope,mc.sort_order,
               mc.updated_by,mc.updated_at,mc.row_version,COALESCE(counter.current_value,0) AS current_sequence
        FROM material_category AS mc
        LEFT JOIN material_code_counter AS counter ON counter.u9_category_code=mc.counter_scope
        """;

    private const string SyncTaskColumns = """
        SELECT id,COALESCE(material_id,removed_material_id) AS material_id,operation,status,correlation_id,payload_json,payload_sha256,attempt_count,next_attempt_at,last_error,
               response_preview,u9_item_id,u9_item_code,created_at,updated_at,material_code_application_id,
               COALESCE(removed_material_code,(SELECT material_code FROM material_master WHERE material_master.id=u9_material_sync_task.material_id)) material_code,
               (SELECT material_kind FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) material_kind,
               (SELECT name FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) material_name,
               (SELECT specification FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) specification,
               (SELECT brand FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) brand,
               (SELECT remark FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) remark,
               (SELECT category_code FROM material_master WHERE material_master.id=u9_material_sync_task.material_id) category_code,
               (SELECT project_id FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1) project_id,
               (SELECT project.code FROM project WHERE project.id=(SELECT project_id FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1)) project_code,
               (SELECT project.name FROM project WHERE project.id=(SELECT project_id FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1)) project_name,
               (SELECT bom_header_kind FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1) bom_header_kind,
               COALESCE(
                   (SELECT requested_by FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1),
                   (SELECT created_by FROM material_master WHERE material_master.id=u9_material_sync_task.material_id)) requested_by,
               COALESCE(
                   (SELECT requested_at FROM material_code_application WHERE material_code_application.material_id=u9_material_sync_task.material_id ORDER BY requested_at DESC LIMIT 1),
                   (SELECT created_at FROM material_master WHERE material_master.id=u9_material_sync_task.material_id)) requested_at
        """;
    private const string SyncTaskSelect = SyncTaskColumns + "\nFROM u9_material_sync_task";

    // Successful transitions and their audit entries share the same transaction and timestamp.
    private const string SyncTaskSelectWithCompletedBy = SyncTaskColumns + """
        , CASE WHEN status='Succeeded' THEN (
            SELECT MIN(audit.actor)
            FROM audit_entry AS audit FORCE INDEX (ix_audit_entity_recent)
            WHERE audit.entity_type='PdmMaterial'
              AND audit.entity_id=BIN_TO_UUID(COALESCE(u9_material_sync_task.material_id,u9_material_sync_task.removed_material_id))
              AND audit.occurred_at=u9_material_sync_task.updated_at
              AND audit.action_name IN ('u9.material.sync.created','u9.material.sync.updated','u9.material.sync.idempotent-hit')
            HAVING COUNT(DISTINCT audit.actor)=1
        ) END completed_by
        FROM u9_material_sync_task
        """;

    private const string MaterialCodeApplicationSelect = """
        SELECT id,project_id,bom_item_id,bom_header_kind,status,requested_by,requested_at,decided_by,decided_at,decision_comment,material_id,material_code,row_version,approval_workflow_json,company_id,request_snapshot,
               COALESCE(source_project_code,(SELECT code FROM project WHERE project.id=material_code_application.project_id)) project_code,
               COALESCE(source_project_name,(SELECT name FROM project WHERE project.id=material_code_application.project_id)) project_name,
               (SELECT name FROM bom_item WHERE bom_item.id=material_code_application.bom_item_id) bom_item_name,
               COALESCE((SELECT name FROM bom_item WHERE bom_item.id=material_code_application.bom_item_id),
                        (SELECT name FROM material_master WHERE material_master.id=material_code_application.material_id)) application_name,
               (SELECT category_code FROM material_master WHERE material_master.id=material_code_application.material_id) category_code,
                (SELECT material_code FROM material_master WHERE material_master.id=material_code_application.material_id) requested_material_code,
               COALESCE((SELECT u9_sync_confirmed FROM material_master WHERE material_master.id=material_code_application.material_id),0) u9_sync_confirmed,
               (SELECT id FROM u9_material_sync_task WHERE u9_material_sync_task.material_id=material_code_application.material_id AND status<>'Superseded' ORDER BY created_at DESC LIMIT 1) sync_task_id,
               (SELECT status FROM u9_material_sync_task WHERE u9_material_sync_task.material_id=material_code_application.material_id AND status<>'Superseded' ORDER BY created_at DESC LIMIT 1) sync_status,
               (SELECT last_error FROM u9_material_sync_task WHERE u9_material_sync_task.material_id=material_code_application.material_id AND status<>'Superseded' ORDER BY created_at DESC LIMIT 1) sync_error,
               (SELECT specification FROM bom_item WHERE bom_item.id=material_code_application.bom_item_id) specification,
               (SELECT brand FROM bom_item WHERE bom_item.id=material_code_application.bom_item_id) brand,
               (SELECT remark FROM bom_item WHERE bom_item.id=material_code_application.bom_item_id) remark
        FROM material_code_application
        """;

    private sealed class MaterialRow
    {
        public Guid Id { get; init; }
        public string MaterialCode { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string MaterialKind { get; init; } = string.Empty;
        public string SupplyMode { get; init; } = string.Empty;
        public string UnitCode { get; init; } = string.Empty;
        public string? Specification { get; init; }
        public string? Material { get; init; }
        public string? Remark { get; init; }
        public string? Brand { get; init; }
        public string? DisplayBrand { get; init; }
        public string? SurfaceTreatment { get; init; }
        public string? PurchaseLink { get; init; }
        public string? SelectionAdvice { get; init; }
        public decimal? ReferencePrice { get; init; }
        public string? Model3DLink { get; init; }
        public string? DocumentLink { get; init; }
        public bool IsRecommended { get; init; }
        public Guid? CoverImageAttachmentId { get; init; }
        public int ReferenceCount { get; init; }
        public int Model3DAttachmentCount { get; init; }
        public int DocumentAttachmentCount { get; init; }
        public int Drawing2DAttachmentCount { get; init; }
        public int? EnabledDrawing2DVersion { get; init; }
        public int? EnabledModel3DVersion { get; init; }
        public decimal? Weight { get; init; }
        public string? WeightUnit { get; init; }
        public Guid? SourceBomItemId { get; init; }
        public string ApprovalStatus { get; init; } = string.Empty;
        public string? ApprovedBy { get; init; }
        public DateTime? ApprovedAt { get; init; }
        public string? U9CategoryCode { get; init; }
        public string? U9ItemId { get; init; }
        public string? U9ItemCode { get; init; }
        public bool U9SyncConfirmed { get; init; }
        public string SourceSystem { get; init; } = nameof(MaterialDataSource.Pdm);
        public string MasterOwner { get; init; } = nameof(MaterialMasterOwner.Pdm);
        public DateTime? LastU9SyncedAt { get; init; }
        public string? U9ReconciliationMessage { get; init; }
        public DateTime? U9ReconciledAt { get; init; }
        public bool? U9IsEffective { get; init; }
        public string SyncStatus { get; init; } = string.Empty;
        public string CreatedBy { get; init; } = string.Empty;
        public DateTime CreatedAt { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
        public string? CategoryCode { get; init; }
        public bool IsArchived { get; init; }
        public string? ArchivedBy { get; init; }
        public DateTime? ArchivedAt { get; init; }
    }

    private sealed class MaterialAttachmentRow
    {
        public int VersionNumber { get; init; }
        public bool IsEnabled { get; init; }
        public bool IsRemoved { get; init; }
        public string? EnabledBy { get; init; }
        public DateTime? EnabledAt { get; init; }
        public Guid Id { get; init; }
        public Guid MaterialId { get; init; }
        public string AttachmentKind { get; init; } = string.Empty;
        public string OriginalFileName { get; init; } = string.Empty;
        public string StorageRoot { get; init; } = string.Empty;
        public string StorageRelativePath { get; init; } = string.Empty;
        public long FileLength { get; init; }
        public string Sha256 { get; init; } = string.Empty;
        public string UploadedBy { get; init; } = string.Empty;
        public DateTime UploadedAt { get; init; }
    }

    private sealed class CategoryRow
    {
        public string CategoryCode { get; init; } = string.Empty;
        public string CategoryName { get; init; } = string.Empty;
        public string? ParentCode { get; init; }
        public string? U9CategoryId { get; init; }
        public string? PdmKind { get; init; }
        public string DefaultSupplyMode { get; init; } = string.Empty;
        public bool AllowCreate { get; init; }
        public bool IsVisible { get; init; }
        public bool IsActive { get; init; }
        public string NumberPrefix { get; init; } = string.Empty;
        public int SequenceLength { get; init; }
        public string CounterScope { get; init; } = string.Empty;
        public int SortOrder { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
        public long RowVersion { get; init; }
        public long CurrentSequence { get; init; }
    }

    private sealed class CategoryRuleRow
    {
        public string PdmKind { get; init; } = string.Empty;
        public string U9CategoryCode { get; init; } = string.Empty;
        public string U9CategoryName { get; init; } = string.Empty;
        public string DefaultSupplyMode { get; init; } = string.Empty;
        public bool IsEnabled { get; init; }
        public string UpdatedBy { get; init; } = string.Empty;
        public DateTime UpdatedAt { get; init; }
    }

    private sealed class SyncTaskRow
    {
        public Guid? MaterialCodeApplicationId { get; init; }
        public Guid Id { get; init; }
        public Guid MaterialId { get; init; }
        public string Operation { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string CorrelationId { get; init; } = string.Empty;
        public string PayloadJson { get; init; } = string.Empty;
        public string PayloadSha256 { get; init; } = string.Empty;
        public int AttemptCount { get; init; }
        public DateTime? NextAttemptAt { get; init; }
        public string? LastError { get; init; }
        public string? ResponsePreview { get; init; }
        public string? U9ItemId { get; init; }
        public string? U9ItemCode { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime UpdatedAt { get; init; }
        public string? MaterialCode { get; init; }
        public string? MaterialKind { get; init; }
        public string? MaterialName { get; init; }
        public string? Specification { get; init; }
        public string? Brand { get; init; }
        public string? Remark { get; init; }
        public string? CategoryCode { get; init; }
        public Guid? ProjectId { get; init; }
        public string? ProjectCode { get; init; }
        public string? ProjectName { get; init; }
        public string? BomHeaderKind { get; init; }
        public string? RequestedBy { get; init; }
        public DateTime? RequestedAt { get; init; }
        public string? CompletedBy { get; init; }
    }

    private sealed class SyncBatchRow
    {
        public Guid Id { get; init; }
        public string Status { get; init; } = string.Empty;
        public string RequestedBy { get; init; } = string.Empty;
        public string RequestedRole { get; init; } = string.Empty;
        public int TotalCount { get; init; }
        public int CompletedCount { get; init; }
        public int SucceededCount { get; init; }
        public int WaitingCount { get; init; }
        public int FailedCount { get; init; }
        public Guid? CurrentTaskId { get; init; }
        public string? CurrentMaterialCode { get; init; }
        public string? LastError { get; init; }
        public DateTime CreatedAt { get; init; }
        public DateTime? StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
    }

    private sealed class SyncBatchItemRow
    {
        public Guid Id { get; init; }
        public Guid BatchId { get; init; }
        public Guid TaskId { get; init; }
        public int OrdinalNo { get; init; }
        public string Status { get; init; } = string.Empty;
        public string? Message { get; init; }
        public DateTime? StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public DateTime? LeaseExpiresAt { get; init; }
    }

    private sealed class SyncBatchCountsRow
    {
        public int TotalCount { get; init; }
        public int CompletedCount { get; init; }
        public int SucceededCount { get; init; }
        public int WaitingCount { get; init; }
        public int FailedCount { get; init; }
    }

    private sealed class IntegrationRow
    {
        public string BaseUrl { get; init; } = string.Empty;
        public string EnterpriseCode { get; init; } = string.Empty;
        public string OrganizationCode { get; init; } = string.Empty;
        public string UserCode { get; init; } = string.Empty;
        public string ClientId { get; init; } = string.Empty;
        public string ClientSecretCiphertext { get; init; } = string.Empty;
        public string ItemCreatePath { get; init; } = string.Empty;
        public string ItemQueryPath { get; init; } = string.Empty;
        public string ItemModifyPath { get; init; } = string.Empty;
        public string ItemDeletePath { get; init; } = string.Empty;
        public string CustomerQueryPath { get; init; } = U9MaterialContract.CustomerReferencePath;
        public string BomCreatePath { get; init; } = U9BomContract.CreatePath;
        public string BomQueryPath { get; init; } = U9BomContract.QueryPath;
        public string BomModifyPath { get; init; } = U9BomContract.ModifyPath;
        public string BomDeletePath { get; init; } = U9BomContract.DeletePath;
        public string BomBatchUnapprovePath { get; init; } = U9BomContract.BatchUnApprovePath;
        public string BomBipQueryPagePath { get; init; } = U9BomContract.BipQueryPagePath;
        public string UnitCodeMappingJson { get; init; } = "{}";
        public bool WriteEnabled { get; init; }
        public string? UpdatedBy { get; init; }
        public DateTime? UpdatedAt { get; init; }
    }

    private sealed class FullSyncRunRow
    {
        public string? ProgressJson { get; init; }
        public string Id { get; init; } = string.Empty;
        public string TriggerKind { get; init; } = string.Empty;
        public string Status { get; init; } = string.Empty;
        public string CategoryCodesJson { get; init; } = "[]";
        public string CategoryResultsJson { get; init; } = "[]";
        public int CategoryCount { get; init; }
        public int CompletedCategoryCount { get; init; }
        public int DiscoveredCount { get; init; }
        public int CreatedCount { get; init; }
        public int RefreshedCount { get; init; }
        public int SkippedCount { get; init; }
        public int FailedCategoryCount { get; init; }
        public string? LastError { get; init; }
        public DateTime StartedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
    }

    private sealed class MaterialCodeApplicationRow
    {
        public Guid? CompanyId { get; init; }
        public string? RequestSnapshot { get; init; }
        public string? ApprovalWorkflowJson { get; init; }
        public Guid Id { get; init; }
        public Guid ProjectId { get; init; }
        public Guid? BomItemId { get; init; }
        public string? BomHeaderKind { get; init; }
        public string Status { get; init; } = string.Empty;
        public string RequestedBy { get; init; } = string.Empty;
        public DateTime RequestedAt { get; init; }
        public string? DecidedBy { get; init; }
        public DateTime? DecidedAt { get; init; }
        public string? DecisionComment { get; init; }
        public Guid? MaterialId { get; init; }
        public string? MaterialCode { get; init; }
        public long RowVersion { get; init; }
        public string? BomItemName { get; init; }
        public string? ApplicationName { get; init; }
        public string? ProjectCode { get; init; }
        public string? ProjectName { get; init; }
        public string? CategoryCode { get; init; }
        public string? RequestedMaterialCode { get; init; }
        public bool U9SyncConfirmed { get; init; }
        public Guid? SyncTaskId { get; init; }
        public string? SyncStatus { get; init; }
        public string? SyncError { get; init; }
        public string? Specification { get; init; }
        public string? Brand { get; init; }
        public string? Remark { get; init; }
    }

    private sealed class ApplicationWorkflowAuditRow
    {
        public string EntityId { get; init; } = string.Empty;
        public string ActionName { get; init; } = string.Empty;
        public string? Detail { get; init; }
        public DateTime OccurredAt { get; init; }
    }

    private sealed record ApplicationWorkflowAudit(string State, string? Detail);

    private sealed record ApplicationWorkflowContext(
        IReadOnlyDictionary<Guid, ApplicationWorkflowAudit> States,
        IReadOnlySet<string> CompletedBomCodes);

    private static long MaximumSequence(int sequenceLength) =>
        checked((long)Math.Pow(10, sequenceLength) - 1);
}
