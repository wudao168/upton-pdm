using System.Text.Json;
using Dapper;
using Upton.Pdm.Application;
using Upton.Pdm.Domain;

namespace Upton.Pdm.Infrastructure;

public sealed partial class MySqlPdmRepository
{
    public async Task<BomEntryOptions> ReadBomEntryOptionsAsync(Guid companyId, CancellationToken ct)
    {
        await using var db = await OpenAsync(ct);
        var json = await db.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key=@Key",
            new { Key = BomEntryOptionsKey(companyId) }, cancellationToken: ct));
        return json is null ? BomEntryOptions.Empty : JsonSerializer.Deserialize<BomEntryOptions>(json, jsonOptions)!;
    }

    public async Task<BomEntryOptions> SaveBomEntryOptionsAsync(Guid companyId, BomEntryOptions options, CancellationToken ct)
    {
        var saved = options with { Revision = options.Revision + 1 };
        var json = JsonSerializer.Serialize(saved, jsonOptions);
        const int mediumTextMaxBytes = 16_777_215;
        if (System.Text.Encoding.UTF8.GetByteCount(json) > mediumTextMaxBytes)
            throw new PdmRuleException("BOM属性候选项配置过大，请减少材质关联项目。");
        await using var db = await OpenAsync(ct);
        var sql = options.Revision == 0
            ? "INSERT IGNORE INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES(@Key,@Value,UTC_TIMESTAMP(6))"
            : "UPDATE pdm_system_setting SET setting_value=@Value,updated_at=UTC_TIMESTAMP(6) WHERE setting_key=@Key AND JSON_EXTRACT(setting_value,'$.revision')=@Revision";
        if (await db.ExecuteAsync(new CommandDefinition(sql,
            new { Key = BomEntryOptionsKey(companyId), Value = json, options.Revision },
            cancellationToken: ct)) != 1)
            throw new PdmConflictException("BOM属性候选项已被修改，请重新打开设置再编辑。");
        return saved;
    }

    private static string BomEntryOptionsKey(Guid companyId) => $"bom_entry_options_{companyId:N}";
}

public sealed partial class InMemoryPdmRepository
{
    private readonly Dictionary<Guid, BomEntryOptions> bomEntryOptions = [];

    public Task<BomEntryOptions> ReadBomEntryOptionsAsync(Guid companyId, CancellationToken ct)
    {
        lock (gate) return Task.FromResult(bomEntryOptions.GetValueOrDefault(companyId) ?? BomEntryOptions.Empty);
    }

    public Task<BomEntryOptions> SaveBomEntryOptionsAsync(Guid companyId, BomEntryOptions options, CancellationToken ct)
    {
        lock (gate)
        {
            if ((bomEntryOptions.GetValueOrDefault(companyId)?.Revision ?? 0) != options.Revision)
                throw new PdmConflictException("BOM属性候选项已被修改，请重新打开设置再编辑。");
            var saved = options with { Revision = options.Revision + 1 };
            bomEntryOptions[companyId] = saved;
            return Task.FromResult(saved);
        }
    }
}
