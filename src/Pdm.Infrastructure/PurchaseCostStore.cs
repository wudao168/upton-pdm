using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository : IPurchaseCostStore
{
    public async Task<PurchaseCostSettings?> ReadSettingsAsync(Guid company, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var json = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT payload_json FROM purchase_cost_sync_setting WHERE company_id=@company", new { company }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<PurchaseCostSettings>(json, jsonOptions);
    }

    public async Task<PurchaseCostSettings> SaveSettingsAsync(Guid company, PurchaseCostSettings settings, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var saved = settings with { RowVersion = settings.RowVersion + 1 };
        var sql = settings.RowVersion == 0
            ? "INSERT IGNORE INTO purchase_cost_sync_setting(company_id,row_version,auto_sync_enabled,payload_json) VALUES (@company,1,@enabled,@payload)"
            : """
              UPDATE purchase_cost_sync_setting SET row_version=row_version+1, auto_sync_enabled=@enabled, payload_json=@payload
              WHERE company_id=@company AND row_version=@expected
              """;
        var count = await connection.ExecuteAsync(new CommandDefinition(sql,
            new { company, enabled = settings.AutoSyncEnabled, expected = settings.RowVersion, payload = JsonSerializer.Serialize(saved, jsonOptions) }, cancellationToken: ct));
        if (count != 1) throw new PdmConflictException("未税成本设置已变化，请刷新后重新保存。");
        return saved;
    }

    public async Task<PurchaseCostRun?> ReadRunAsync(Guid company, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var row = await connection.QuerySingleOrDefaultAsync<PurchaseCostRunRow>(new CommandDefinition("""
            SELECT status AS Status, actor AS Actor, started_at AS StartedAt, completed_at AS CompletedAt, last_success_at AS LastSuccessAt,
              total AS Total, processed AS Processed, matched AS Matched, last_error AS LastError, organization_code AS Organization, currency AS Currency
            FROM purchase_cost_sync_run WHERE company_id=@company
            """, new { company }, cancellationToken: ct));
        return row is null ? null : new(row.Status, row.Actor, ToOffset(row.StartedAt), ToOffset(row.CompletedAt),
            ToOffset(row.LastSuccessAt), row.Total, row.Processed, row.Matched, row.LastError, row.Organization, row.Currency);
    }

    public async Task<IReadOnlyList<Guid>> ListCandidatesAsync(CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var ids = await connection.QueryAsync<Guid>(new CommandDefinition("""
            SELECT company_id FROM purchase_cost_sync_setting WHERE auto_sync_enabled=1
            UNION SELECT company_id FROM purchase_cost_sync_run WHERE status IN ('Queued','Running')
            UNION SELECT company_id FROM spare_purchase_cost_request WHERE status IN ('Queued','Running')
            """, cancellationToken: ct));
        return ids.ToArray();
    }

    public async Task QueueAsync(Guid company, string actor, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO purchase_cost_sync_run(company_id,status,actor) VALUES (@company,'Queued',@actor)
            ON DUPLICATE KEY UPDATE
              actor=IF(status IN ('Queued','Running'),actor,@actor),
              status=IF(status='Running',status,'Queued')
            """, new { company, actor }, cancellationToken: ct));
    }

    public async Task StartAsync(Guid company, PurchaseCostSettings settings, string actor, DateTimeOffset started, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO purchase_cost_sync_run(company_id,status,actor,started_at,organization_code,currency) VALUES (@company,'Running',@actor,@time,@org,@currency)
            ON DUPLICATE KEY UPDATE actor=IF(status='Queued',actor,@actor), status='Running', started_at=@time,
              completed_at=NULL,last_error=NULL,total=0,processed=0,matched=0,
              last_success_at=IF(organization_code=@org AND currency=@currency,last_success_at,NULL),organization_code=@org,currency=@currency
            """, new { company, actor, time = started.UtcDateTime, org = settings.U9OrganizationCode, currency = settings.Currency }, cancellationToken: ct));
    }

    public async Task ProgressAsync(Guid company, DateTimeOffset started, int total, int processed, int matched, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE purchase_cost_sync_run SET total=@total,processed=@processed,matched=@matched
            WHERE company_id=@company AND status='Running' AND started_at=@started
            """, new { company, started = started.UtcDateTime, total, processed, matched }, cancellationToken: ct));
        if (affected != 1) throw new PdmConflictException("采购价同步任务状态已变化。");
    }

    public async Task PublishAsync(Guid company, PurchaseCostSettings settings, IReadOnlyList<SparePurchasePrice> prices,
        DateTimeOffset started, DateTimeOffset completed, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE purchase_cost_sync_run SET status='Succeeded',last_error=NULL,completed_at=@time,last_success_at=@time
            WHERE company_id=@company AND status='Running' AND started_at=@started
            """, new { company, started = started.UtcDateTime, time = completed.UtcDateTime }, transaction, cancellationToken: ct));
        if (affected != 1) throw new PdmConflictException("采购价同步任务状态已变化。");
        await WriteSparePurchasePricesAsync(connection, transaction, company, settings.U9OrganizationCode, settings.Currency, prices, ct);
        await transaction.CommitAsync(ct);
    }

    public async Task FailAsync(Guid company, DateTimeOffset started, DateTimeOffset completed, string error, CancellationToken ct)
    {
        await using var connection = await OpenAsync(ct);
        await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE purchase_cost_sync_run SET status='Failed', last_error=@error, completed_at=@time
            WHERE company_id=@company AND status='Running' AND started_at=@started
            """, new { company, started = started.UtcDateTime, time = completed.UtcDateTime, error }, cancellationToken: ct));
    }

    private static DateTimeOffset? ToOffset(DateTime? value) =>
        value is { } time ? new(DateTime.SpecifyKind(time, DateTimeKind.Utc)) : null;

    private sealed record PurchaseCostRunRow(string Status, string Actor, DateTime? StartedAt, DateTime? CompletedAt,
        DateTime? LastSuccessAt, int Total, int Processed, int Matched, string? LastError, string? Organization, string? Currency);
}

public sealed partial class InMemoryPdmRepository : IPurchaseCostStore
{
    private readonly Dictionary<Guid, PurchaseCostSettings> purchaseCostSettings = [];
    private readonly Dictionary<Guid, PurchaseCostRun> purchaseCostRuns = [];

    public Task<PurchaseCostSettings?> ReadSettingsAsync(Guid company, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(purchaseCostSettings.GetValueOrDefault(company));
    }

    public Task<PurchaseCostSettings> SaveSettingsAsync(Guid company, PurchaseCostSettings settings, CancellationToken ct)
    {
        lock (gate)
        {
            if ((purchaseCostSettings.GetValueOrDefault(company)?.RowVersion ?? 0) != settings.RowVersion)
                throw new PdmConflictException("未税成本设置已变化，请刷新后重新保存。");
            var saved = settings with { RowVersion = settings.RowVersion + 1 };
            purchaseCostSettings[company] = saved;
            return Task.FromResult(saved);
        }
    }

    public Task<PurchaseCostRun?> ReadRunAsync(Guid company, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(purchaseCostRuns.GetValueOrDefault(company));
    }

    public Task<IReadOnlyList<Guid>> ListCandidatesAsync(CancellationToken ct)
    {
        lock (gate) return Task.FromResult<IReadOnlyList<Guid>>(purchaseCostSettings.Where(pair => pair.Value.AutoSyncEnabled).Select(pair => pair.Key)
            .Union(purchaseCostRuns.Where(pair => pair.Value.Status is "Queued" or "Running").Select(pair => pair.Key))
            .Union(spareCostRequests.Values.Where(request => request.Status is "Queued" or "Running").Select(request => request.Company)).ToArray());
    }

    public Task QueueAsync(Guid company, string actor, CancellationToken ct)
    {
        lock (gate)
        {
            var run = purchaseCostRuns.GetValueOrDefault(company);
            if (run?.Status is not ("Running" or "Queued"))
                purchaseCostRuns[company] = run is null ? new("Queued", actor, null, null, null, 0, 0, 0, null)
                    : run with { Status = "Queued", Actor = actor };
        }
        return Task.CompletedTask;
    }

    public Task StartAsync(Guid company, PurchaseCostSettings settings, string actor, DateTimeOffset started, CancellationToken ct)
    {
        lock (gate)
        {
            var previous = purchaseCostRuns.GetValueOrDefault(company);
            purchaseCostRuns[company] = new("Running", previous?.Status == "Queued" ? previous.Actor : actor, started, null,
                previous?.SameSource(settings) == true ? previous.LastSuccessAt : null, 0, 0, 0, null, settings.U9OrganizationCode, settings.Currency);
        }
        return Task.CompletedTask;
    }

    public Task ProgressAsync(Guid company, DateTimeOffset started, int total, int processed, int matched, CancellationToken ct)
    {
        lock (gate)
        {
            var run = CurrentRun(company, started);
            purchaseCostRuns[company] = run with { Total = total, Processed = processed, Matched = matched };
        }
        return Task.CompletedTask;
    }

    public Task PublishAsync(Guid company, PurchaseCostSettings settings, IReadOnlyList<SparePurchasePrice> prices,
        DateTimeOffset started, DateTimeOffset completed, CancellationToken ct)
    {
        lock (gate)
        {
            ct.ThrowIfCancellationRequested();
            var run = CurrentRun(company, started);
            ((ISparePartStore)this).SavePricesAsync(company, settings.U9OrganizationCode, settings.Currency, prices, ct).GetAwaiter().GetResult();
            purchaseCostRuns[company] = run with { Status = "Succeeded", LastError = null, CompletedAt = completed, LastSuccessAt = completed };
        }
        return Task.CompletedTask;
    }

    public Task FailAsync(Guid company, DateTimeOffset started, DateTimeOffset completed, string error, CancellationToken ct)
    {
        lock (gate)
        {
            var run = purchaseCostRuns[company];
            if (run.Status == "Running" && run.StartedAt == started)
                purchaseCostRuns[company] = run with { Status = "Failed", LastError = error, CompletedAt = completed };
        }
        return Task.CompletedTask;
    }

    private PurchaseCostRun CurrentRun(Guid company, DateTimeOffset started) =>
        purchaseCostRuns.TryGetValue(company, out var run) && run.Status == "Running" && run.StartedAt == started
            ? run : throw new PdmConflictException("采购价同步任务状态已变化。");
}
