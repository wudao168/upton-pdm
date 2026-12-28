using System.Text.Json;
using Dapper;
using MySqlConnector;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlMaterialRepository
{
    public async Task<IReadOnlyDictionary<string, int>> CountMaterialsByCategoryAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        // material_code 为唯一键。分类统计含已停用料品和 BOM 表头，与对账覆盖的主档口径一致。
        var rows = await connection.QueryAsync<(string Code, int Count)>(new CommandDefinition(
            "SELECT category_code, COUNT(*) FROM material_master WHERE category_code IS NOT NULL GROUP BY category_code",
            cancellationToken: cancellationToken));
        return rows.ToDictionary(row => row.Code, row => row.Count, StringComparer.OrdinalIgnoreCase);
    }

    public async Task<U9MaterialFullSyncRun?> GetLatestCompletedU9MaterialFullSyncRunAsync(CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken);
        var row = await connection.QueryFirstOrDefaultAsync<FullSyncRunRow>(new CommandDefinition(
            "SELECT * FROM u9_material_full_sync_run WHERE completed_at IS NOT NULL ORDER BY started_at DESC LIMIT 1",
            cancellationToken: cancellationToken));
        return row is null ? null : MapFullSyncRun(row);
    }

    private async Task<U9MaterialFullSyncSettings> LockSyncSettingsAsync(
        MySqlConnection connection, MySqlTransaction tx, CancellationToken cancellationToken)
    {
        // 旧库可能还没有设置行。先占用唯一键，避免两个首次编辑并发覆盖已保存的范围。
        var json = await connection.QuerySingleAsync<string>(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('u9_material_full_sync',@Value,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_key=setting_key;
            SELECT setting_value FROM pdm_system_setting WHERE setting_key='u9_material_full_sync' FOR UPDATE
            """, new { Value = JsonSerializer.Serialize(U9MaterialFullSyncSettings.Default, jsonOptions) }, tx,
            cancellationToken: cancellationToken));
        return JsonSerializer.Deserialize<U9MaterialFullSyncSettings>(json, jsonOptions) ?? U9MaterialFullSyncSettings.Default;
    }

    private async Task FreezeLegacySyncScopeAsync(MySqlConnection connection, MySqlTransaction tx, CancellationToken cancellationToken)
    {
        var current = await LockSyncSettingsAsync(connection, tx, cancellationToken);
        if (current.CategoryCodes is not null) return;
        var rows = await connection.QueryAsync<CategoryRow>(new CommandDefinition(CategorySelect, transaction: tx,
            cancellationToken: cancellationToken));
        var codes = U9MaterialFullSyncSettings.LegacyCategoryCodes(rows.Select(MapCategory));
        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE pdm_system_setting SET setting_value=JSON_SET(setting_value,'$.categoryCodes',CAST(@Codes AS JSON)),
                updated_at=UTC_TIMESTAMP(6) WHERE setting_key='u9_material_full_sync'
            """, new { Codes = JsonSerializer.Serialize(codes) }, tx, cancellationToken: cancellationToken));
    }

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
        // 旧客户端没有提交分类字段时，不能覆盖另一用户刚保存的范围。
        await using var tx = await connection.BeginTransactionAsync(cancellationToken);
        if (settings.CategoryCodes is null)
            settings = settings with { CategoryCodes = (await LockSyncSettingsAsync(connection, tx, cancellationToken)).CategoryCodes };
        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('u9_material_full_sync',@Value,UTC_TIMESTAMP(6))
            ON DUPLICATE KEY UPDATE setting_value=@Value,updated_at=UTC_TIMESTAMP(6)
            """, new { Value = JsonSerializer.Serialize(settings, jsonOptions) }, tx, cancellationToken: cancellationToken));
        await tx.CommitAsync(cancellationToken);
        return settings;
    }
}
