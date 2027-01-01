using System.Collections.Concurrent;
using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class U9SyncPolicyStore(IOptions<PdmDatabaseOptions> options) : IU9SyncPolicyStore
{
    private readonly ConcurrentDictionary<string, U9SyncTimingPolicy> memory = new();
    private static string Key(string job, Guid? company) => $"u9-sync-time:{job}:{company:N}";
    private bool UsesMySql => options.Value.Provider.Equals("MySql", StringComparison.OrdinalIgnoreCase);

    public async Task<U9SyncTimingPolicy?> ReadAsync(string job, Guid? company, CancellationToken ct)
    {
        var key = Key(job, company);
        if (!UsesMySql) return memory.GetValueOrDefault(key);
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        await db.OpenAsync(ct);
        var payload = await db.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key=@key", new { key }, cancellationToken: ct));
        return payload is null ? null : JsonSerializer.Deserialize<U9SyncTimingPolicy>(payload);
    }

    public async Task SaveAsync(string job, Guid? company, U9SyncTimingPolicy policy, CancellationToken ct)
    {
        policy.Validate();
        var key = Key(job, company);
        if (!UsesMySql)
        {
            memory[key] = policy;
            return;
        }
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        await db.OpenAsync(ct);
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES(@key,@payload,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=@payload,updated_at=UTC_TIMESTAMP(6)
            """, new { key, payload = JsonSerializer.Serialize(policy) }, cancellationToken: ct));
    }
}
