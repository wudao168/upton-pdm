using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    private const string SpareCostRequestFields = """
        id AS Id, company_id AS Company, actor AS Actor, organization_code AS Organization, currency AS Currency,
        material_codes AS MaterialCodes, requested_at AS RequestedAt, status AS Status, matched AS Matched, last_error AS Error
        """;

    public async Task EnqueueSpareAsync(SparePurchaseCostRequest request, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO spare_purchase_cost_request(id,company_id,actor,organization_code,currency,material_codes,requested_at)
            VALUES (@Id,@Company,@Actor,@Organization,@Currency,@Codes,@Time)
            """, new { request.Id, request.Company, request.Actor, request.Organization, request.Currency,
                Codes = JsonSerializer.Serialize(request.MaterialCodes), Time = request.RequestedAt.UtcDateTime }, cancellationToken: ct));
    }

    public async Task<SparePurchaseCostStatus?> ReadSpareAsync(Guid company, Guid id, string actor, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<SpareCostStatusRow>(new CommandDefinition("""
            SELECT id AS RequestId, status AS Status, matched AS Matched, last_error AS Error FROM spare_purchase_cost_request
            WHERE company_id=@company AND id=@id AND actor=@actor
            """, new { company, id, actor }, cancellationToken: ct));
        return row is null ? null : new(row.RequestId, row.Status, row.Matched, row.Error);
    }

    public async Task<bool> HasPendingSparesAsync(Guid company, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM spare_purchase_cost_request WHERE status IN ('Queued','Running') AND company_id=@company)
            """, new { company }, cancellationToken: ct)) == 1;
    }

    public async Task<IReadOnlyList<SparePurchaseCostRequest>> ListPendingSparesAsync(Guid company, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var rows = await connection.QueryAsync<SpareCostRequestRow>(new CommandDefinition($"""
            SELECT {SpareCostRequestFields} FROM spare_purchase_cost_request
            WHERE company_id=@company AND status IN ('Queued','Running')
            ORDER BY requested_at,id LIMIT 100
            """, new { company }, cancellationToken: ct));
        return rows.Select(row => row.ToRequest()).ToArray();
    }

    public async Task StartSparesAsync(Guid company, Guid[] requests, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE spare_purchase_cost_request SET status='Running'
            WHERE company_id=@company AND id IN @requests AND status='Queued'
            """, new { company, requests }, cancellationToken: ct));
    }

    public async Task CompleteSparesAsync(Guid company, string organization, string currency, IReadOnlyList<SparePurchasePrice> prices,
        IReadOnlyDictionary<Guid, int> matched, DateTimeOffset completed, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var group in matched.GroupBy(pair => pair.Value))
        {
            var requests = group.Select(pair => pair.Key).ToArray();
            var updated = await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE spare_purchase_cost_request SET status='Succeeded', matched=@count, completed_at=@time, material_codes=JSON_ARRAY()
                WHERE company_id=@company AND id IN @requests AND organization_code=@organization AND currency=@currency AND status='Running'
                """, new { company, requests, count = group.Key, time = completed.UtcDateTime, organization, currency },
                transaction, cancellationToken: ct));
            if (updated != requests.Length) throw new PdmConflictException("备件采购价同步任务状态已变化。");
        }
        await WriteSparePurchasePricesAsync(connection, transaction, company, organization, currency, prices, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task FailSparesAsync(Guid company, Guid[] requests, string error, DateTimeOffset completed, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE spare_purchase_cost_request SET status='Failed', last_error=@error, completed_at=@time, material_codes=JSON_ARRAY()
            WHERE company_id=@company AND id IN @requests AND status='Running'
            """, new { company, requests, error, time = completed.UtcDateTime }, cancellationToken: ct));
    }

    private sealed record SpareCostStatusRow(Guid RequestId, string Status, int Matched, string? Error);

    private sealed record SpareCostRequestRow(Guid Id, Guid Company, string Actor, string Organization, string Currency,
        string MaterialCodes, DateTime RequestedAt, string Status, int Matched, string? Error)
    {
        public SparePurchaseCostRequest ToRequest() => new(Id, Company, Actor, Organization, Currency,
            JsonSerializer.Deserialize<string[]>(MaterialCodes) ?? [], new(DateTime.SpecifyKind(RequestedAt, DateTimeKind.Utc)), Status, Matched, Error);
    }
}

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<Guid, SparePurchaseCostRequest> spareCostRequests = [];

    public Task EnqueueSpareAsync(SparePurchaseCostRequest request, CancellationToken ct)
    {
        lock (gate) spareCostRequests.Add(request.Id, request);
        return Task.CompletedTask;
    }

    public Task<SparePurchaseCostStatus?> ReadSpareAsync(Guid company, Guid id, string actor, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(spareCostRequests.TryGetValue(id, out var row) && row.Company == company
            && string.Equals(row.Actor, actor, StringComparison.OrdinalIgnoreCase) ? row.Summary() : null);
    }

    public Task<bool> HasPendingSparesAsync(Guid company, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(spareCostRequests.Values.Any(row => row.Company == company && (row.Status is "Queued" or "Running")));
    }

    public Task<IReadOnlyList<SparePurchaseCostRequest>> ListPendingSparesAsync(Guid company, CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<SparePurchaseCostRequest>>(spareCostRequests.Values
            .Where(row => row.Company == company && row.Status is "Queued" or "Running")
            .OrderBy(row => row.RequestedAt).ThenBy(row => row.Id).Take(100).ToArray());
    }

    public Task StartSparesAsync(Guid company, Guid[] requests, CancellationToken ct)
    {
        lock (gate)
            foreach (var id in requests)
                if (spareCostRequests.TryGetValue(id, out var row) && row.Company == company && row.Status == "Queued")
                    spareCostRequests[id] = row with { Status = "Running" };
        return Task.CompletedTask;
    }

    public Task CompleteSparesAsync(Guid company, string organization, string currency, IReadOnlyList<SparePurchasePrice> prices,
        IReadOnlyDictionary<Guid, int> matched, DateTimeOffset completed, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var id in matched.Keys)
                if (!spareCostRequests.TryGetValue(id, out var row) || row.Company != company || row.Status != "Running"
                    || row.Organization != organization || row.Currency != currency)
                    throw new PdmConflictException("备件采购价同步任务状态已变化。");
            ((ISparePartStore)this).SavePricesAsync(company, organization, currency, prices, ct).GetAwaiter().GetResult();
            foreach (var (id, count) in matched)
                spareCostRequests[id] = spareCostRequests[id] with { Status = "Succeeded", Matched = count, MaterialCodes = [] };
        }
        return Task.CompletedTask;
    }

    public Task FailSparesAsync(Guid company, Guid[] requests, string error, DateTimeOffset completed, CancellationToken ct)
    {
        lock (gate)
            foreach (var id in requests)
                if (spareCostRequests.TryGetValue(id, out var row) && row.Company == company && row.Status == "Running")
                    spareCostRequests[id] = row with { Status = "Failed", Error = error, MaterialCodes = [] };
        return Task.CompletedTask;
    }
}
