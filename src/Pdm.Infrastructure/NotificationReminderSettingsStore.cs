using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed class NotificationReminderSettingsStore(IOptions<PdmDatabaseOptions> options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly NotificationReminderPreference Inherited = new();
    private readonly object gate = new();
    private readonly Dictionary<(Guid CompanyId, string Channel, Guid UserId), NotificationReminderPreference> memory = [];
    private bool UsesMySql => string.Equals(options.Value.Provider, "MySql", StringComparison.OrdinalIgnoreCase);

    public async Task<(NotificationReminderPreference Company, NotificationReminderPreference Personal)> ReadAsync(
        Guid companyId, string channel, Guid userId, CancellationToken ct)
    {
        if (!UsesMySql)
        {
            lock (gate)
                return (memory.GetValueOrDefault((companyId, channel, Guid.Empty), Inherited),
                    memory.GetValueOrDefault((companyId, channel, userId), Inherited));
        }

        var keys = new { companyId = companyId.ToString(), channel, userId = userId.ToString(), companyDefault = Guid.Empty.ToString() };
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        var rows = await connection.QueryAsync<PreferenceRow>(new CommandDefinition("""
            SELECT user_id=@companyDefault IsCompanyDefault, rule_json RuleJson, row_version RowVersion
            FROM notification_reminder_preference
            WHERE company_id=@companyId AND channel=@channel AND user_id IN (@companyDefault, @userId)
            """, keys, cancellationToken: ct));
        var company = rows.FirstOrDefault(row => row.IsCompanyDefault)?.ToPreference() ?? Inherited;
        var personal = rows.FirstOrDefault(row => !row.IsCompanyDefault)?.ToPreference() ?? Inherited;
        return (company, personal);
    }

    public async Task SaveAsync(Guid companyId, string channel, Guid userId, NotificationReminderRule? rule, long expectedVersion,
        CancellationToken ct)
    {
        if (!UsesMySql)
        {
            lock (gate)
            {
                var key = (companyId, channel, userId);
                if (memory.GetValueOrDefault(key, Inherited).RowVersion != expectedVersion) throw Conflict();
                memory[key] = new(expectedVersion + 1, rule);
            }
            return;
        }

        var values = new
        {
            companyId = companyId.ToString(),
            channel,
            userId = userId.ToString(),
            ruleJson = rule is null ? null : JsonSerializer.Serialize(rule, Json),
            expectedVersion
        };
        await using var connection = new MySqlConnection(options.Value.ConnectionString);
        if (expectedVersion == 0)
        {
            try
            {
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO notification_reminder_preference(company_id, channel, user_id, rule_json, row_version)
                    VALUES (@companyId, @channel, @userId, @ruleJson, 1)
                    """, values, cancellationToken: ct));
            }
            catch (MySqlException error) when (error.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
            {
                throw Conflict();
            }
            return;
        }

        var affected = await connection.ExecuteAsync(new CommandDefinition("""
            UPDATE notification_reminder_preference SET rule_json=@ruleJson, row_version=row_version+1
            WHERE company_id=@companyId AND channel=@channel AND user_id=@userId AND row_version=@expectedVersion
            """, values, cancellationToken: ct));
        if (affected != 1) throw Conflict();
    }

    private static PdmConflictException Conflict() => new("消息提醒设置已更新，请重新读取后再保存。");

    private sealed class PreferenceRow
    {
        public bool IsCompanyDefault { get; set; }
        public string? RuleJson { get; set; }
        public long RowVersion { get; set; }

        public NotificationReminderPreference ToPreference() =>
            new(RowVersion, RuleJson is null ? null : JsonSerializer.Deserialize<NotificationReminderRule>(RuleJson, Json));
    }
}
