using System.Text.Json;
using Dapper;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlMaterialRepository
{
    public async Task<U9MaterialFullSyncSettings> GetU9MaterialFullSyncSettingsAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var json = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key='u9_material_full_sync'",
            cancellationToken: cancellationToken));
        return json is null ? U9MaterialFullSyncSettings.Default
            : JsonSerializer.Deserialize<U9MaterialFullSyncSettings>(json, jsonOptions) ?? U9MaterialFullSyncSettings.Default;
    }

    public async Task<U9MaterialFullSyncSettings> SaveU9MaterialFullSyncSettingsAsync(
        U9MaterialFullSyncSettings settings, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('u9_material_full_sync',@Value,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=@Value,updated_at=UTC_TIMESTAMP(6)
            """, new { Value = JsonSerializer.Serialize(settings, jsonOptions) }, cancellationToken: cancellationToken));
        return settings;
    }
}
