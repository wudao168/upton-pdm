using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private const string CycleTimeSchemeColumns = """
        id Id, project_number ProjectNumber, project_name ProjectName, customer Customer,
        product_name ProductName, required_cycle_time RequiredCycleTime, author Author, saved_at SavedAt
        """;

    public async Task<CycleTimeSchemePage> ListCycleTimeSchemesAsync(Guid companyId, Guid viewerId, CycleTimeSchemeQuery query, CancellationToken ct)
    {
        var filter = "company_id=@CompanyId AND saved_by=@ViewerId";
        if (query.Search.Length > 0) filter += """
             AND (
                LOCATE(@Search, project_number)>0 OR LOCATE(@Search, project_name)>0
                OR LOCATE(@Search, customer)>0 OR LOCATE(@Search, product_name)>0 OR LOCATE(@Search, author)>0)
            """;
        string? customerPattern = null;
        if (query.Customer.Length > 0)
        {
            // Escape LIKE metacharacters so the filter matches the customer's literal name.
            customerPattern = "%" + query.Customer.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_") + "%";
            filter += " AND customer COLLATE utf8mb4_0900_ai_ci LIKE @CustomerPattern ESCAPE '!'";
        }
        await using var db = await OpenAsync(ct);
        // Both count and page use the same statement snapshot, including when the requested page is empty.
        var rows = (await db.QueryAsync<CycleTimeSchemeRow>(new CommandDefinition($"""
            SELECT totals.Total, history.*
            FROM (SELECT COUNT(*) Total FROM cycle_time_scheme WHERE {filter}) totals
            LEFT JOIN (SELECT {CycleTimeSchemeColumns} FROM cycle_time_scheme
                WHERE {filter} ORDER BY saved_at DESC, id DESC LIMIT @PageSize OFFSET @Offset) history ON TRUE
            ORDER BY history.SavedAt DESC, history.Id DESC
            """, new { CompanyId = companyId, ViewerId = viewerId, query.Search, CustomerPattern = customerPattern, query.PageSize, query.Offset }, cancellationToken: ct))).ToArray();
        return new CycleTimeSchemePage(
            rows.Where(row => row.Id is not null).Select(row => row.Summary()).ToArray(),
            rows[0].Total, query.Page, query.PageSize);
    }

    public async Task<CycleTimeSchemeRecord?> FindCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var row = await db.QuerySingleOrDefaultAsync<CycleTimeSchemeRow>(new CommandDefinition($"""
            SELECT {CycleTimeSchemeColumns}, saved_by SavedBy, content_hash ContentHash, scheme_json SchemeJson
            FROM cycle_time_scheme WHERE company_id=@CompanyId AND id=@Id AND saved_by=@OwnerId
            """, new { CompanyId = companyId, Id = id, OwnerId = ownerId }, cancellationToken: ct));
        return row?.Record();
    }

    public async Task<CycleTimeSchemeSummary> SaveCycleTimeSchemeAsync(Guid companyId, CycleTimeSchemeRecord scheme,
        DateTimeOffset? expectedSavedAt, CancellationToken ct)
    {
        var summary = scheme.Summary;
        await using var db = await OpenAsync(ct);
        var parameters = new
        {
            CompanyId = companyId, summary.Id, summary.ProjectNumber, summary.ProjectName, summary.Customer, summary.ProductName,
            RequiredCycleTime = summary.RequiredCycleTime.GetRawText(), summary.Author, SavedAt = summary.SavedAt.UtcDateTime,
            scheme.SavedBy, scheme.ContentHash, scheme.SchemeJson, ExpectedSavedAt = expectedSavedAt?.UtcDateTime
        };

        if (expectedSavedAt.HasValue)
        {
            // The row key, owner, and previous revision are checked by the same atomic write.
            var updated = await db.ExecuteAsync(new CommandDefinition("""
                UPDATE cycle_time_scheme SET project_number=@ProjectNumber, project_name=@ProjectName, customer=@Customer,
                    product_name=@ProductName, required_cycle_time=@RequiredCycleTime, author=@Author,
                    saved_at=@SavedAt, content_hash=@ContentHash, scheme_json=@SchemeJson
                WHERE company_id=@CompanyId AND id=@Id AND saved_by=@SavedBy AND saved_at=@ExpectedSavedAt AND content_hash<>@ContentHash
                """, parameters, cancellationToken: ct));
            if (updated != 0) return summary;
        }
        else
        {
            try
            {
                await db.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO cycle_time_scheme
                    (company_id, id, project_number, project_name, customer, product_name,
                     required_cycle_time, author, saved_at, saved_by, content_hash, scheme_json)
                    VALUES(@CompanyId, @Id, @ProjectNumber, @ProjectName, @Customer, @ProductName,
                           @RequiredCycleTime, @Author, @SavedAt, @SavedBy, @ContentHash, @SchemeJson)
                    """, parameters, cancellationToken: ct));
                return summary;
            }
            catch (MySqlException error) when (error.Number == 1062)
            {
                // A retry may follow a committed save whose response did not reach the caller.
            }
        }

        var existing = await db.QuerySingleOrDefaultAsync<CycleTimeSchemeRow>(new CommandDefinition($"""
            SELECT {CycleTimeSchemeColumns}, saved_by SavedBy, content_hash ContentHash
            FROM cycle_time_scheme WHERE company_id=@CompanyId AND id=@Id AND (@ExpectedSavedAt IS NULL OR saved_by=@SavedBy)
            """, parameters, cancellationToken: ct))
            ?? throw new PdmNotFoundException("当前公司没有找到此节拍方案。");
        return existing.Record().Replay(scheme, expectedSavedAt.HasValue);
    }

    private sealed class CycleTimeSchemeRow
    {
        public Guid? Id { get; set; }
        public string ProjectNumber { get; set; } = "";
        public string ProjectName { get; set; } = "";
        public string Customer { get; set; } = "";
        public string ProductName { get; set; } = "";
        public string RequiredCycleTime { get; set; } = "";
        public string Author { get; set; } = "";
        public DateTime SavedAt { get; set; }
        public Guid SavedBy { get; set; }
        public byte[] ContentHash { get; set; } = [];
        public string SchemeJson { get; set; } = "";
        public long Total { get; set; }
        public long PayloadBytes { get; set; }

        public CycleTimeSchemeSummary Summary() => new(Id!.Value, ProjectNumber, ProjectName, Customer, ProductName,
            JsonSerializer.Deserialize<JsonElement>(RequiredCycleTime), Author, new DateTimeOffset(DateTime.SpecifyKind(SavedAt, DateTimeKind.Utc)));
        public CycleTimeSchemeRecord Record() => new(Summary(), SavedBy, ContentHash, SchemeJson);
    }
}

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<(Guid Company, Guid Id), CycleTimeSchemeRecord> cycleTimeSchemes = [];

    public Task<CycleTimeSchemePage> ListCycleTimeSchemesAsync(Guid companyId, Guid viewerId, CycleTimeSchemeQuery query, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var schemes = cycleTimeSchemes.Where(pair => pair.Key.Company == companyId && pair.Value.SavedBy == viewerId)
                .Select(pair => pair.Value.Summary)
                .Where(query.Matches).OrderByDescending(scheme => scheme.SavedAt).ThenByDescending(scheme => scheme.Id).ToArray();
            return Task.FromResult(new CycleTimeSchemePage(schemes.Skip(query.Offset).Take(query.PageSize).ToArray(),
                schemes.Length, query.Page, query.PageSize));
        }
    }

    public Task<CycleTimeSchemeRecord?> FindCycleTimeSchemeAsync(Guid companyId, Guid ownerId, Guid id, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate) return Task.FromResult(FindOwnedCycleTimeScheme(companyId, ownerId, id));
    }

    private CycleTimeSchemeRecord? FindOwnedCycleTimeScheme(Guid companyId, Guid ownerId, Guid id) =>
        cycleTimeSchemes.TryGetValue((companyId, id), out var scheme) && scheme.SavedBy == ownerId ? scheme : null;

    public Task<CycleTimeSchemeSummary> SaveCycleTimeSchemeAsync(Guid companyId, CycleTimeSchemeRecord scheme,
        DateTimeOffset? expectedSavedAt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (gate)
        {
            var key = (companyId, scheme.Summary.Id);
            if (cycleTimeSchemes.TryGetValue(key, out var existing))
            {
                if (expectedSavedAt != existing.Summary.SavedAt || existing.SavedBy != scheme.SavedBy ||
                    existing.ContentHash.AsSpan().SequenceEqual(scheme.ContentHash))
                    return Task.FromResult(existing.Replay(scheme, expectedSavedAt.HasValue));
            }
            else if (expectedSavedAt.HasValue)
                throw new PdmNotFoundException("当前公司没有找到此节拍方案。");

            cycleTimeSchemes[key] = scheme;
            return Task.FromResult(scheme.Summary);
        }
    }
}
