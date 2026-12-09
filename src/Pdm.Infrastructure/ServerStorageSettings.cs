using System.Text.Json;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;
using Upton.Pdm.Application;

namespace Upton.Pdm.Infrastructure;

public sealed record ServerStorageSettings
{
    public long Version { get; init; }
    public string ProjectFileRoot { get; init; } = "";
    public string OplAttachmentRoot { get; init; } = "";
    public string LegacyOplAttachmentRoot { get; init; } = "";
    public string ProgramTemplateRoot { get; init; } = "";
    public string UploadTempRoot { get; init; } = "";
    public string BrowserCadArchiveRoot { get; init; } = "";
    public string ConversionWorkRoot { get; init; } = "";
    public string ClientLogRoot { get; init; } = "";
    public bool UsesFixedRuntimeDirectories { get; init; }
    public string BackupRoot { get; init; } = "";
    // These are migration targets, never live database/key/remote-agent switches.
    public string DatabaseDataTarget { get; init; } = "";
    public string SecretsTarget { get; init; } = "";
    public string PreviewAgentWorkTarget { get; init; } = "";
    public IReadOnlyDictionary<string, string[]> HistoricalRoots { get; init; } = new Dictionary<string, string[]>();
}

public sealed class ServerStorageSettingsStore(IOptions<PdmDatabaseOptions> options, TimeProvider clock)
{
    private const string Key = "server_storage_locations";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim gate = new(1, 1);
    private ServerStorageSettings? memory;

    public async Task InitializeFreshInstallAsync(FreshServerStorageDefaults defaults, MySqlMigrationRunner migrations, CancellationToken ct)
    {
        if (!IsMySql || !options.Value.RunMigrations)
            throw new PdmRuleException("首次安装存储初始化需要启用迁移的全新 MySQL 数据库。");
        var connectionString = new MySqlConnectionStringBuilder(options.Value.ConnectionString) { Pooling = false };
        if (string.IsNullOrWhiteSpace(connectionString.Database))
            throw new PdmRuleException("请选择本次首装创建的空白数据库。");

        // The non-pooled connection owns the installation lock until both migration and the settings transaction finish.
        await using var db = new MySqlConnection(connectionString.ConnectionString);
        await db.OpenAsync(ct);
        var locked = await db.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT GET_LOCK(SHA2(CONCAT('UPLM-FreshStorage:',DATABASE()),256),0)", cancellationToken: ct));
        if (locked != 1) throw new PdmConflictException("该数据库正在进行首装初始化，请等待本次安装完成。");
        var hasSchema = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM information_schema.tables WHERE table_schema=DATABASE())
                OR EXISTS(SELECT 1 FROM information_schema.routines WHERE routine_schema=DATABASE())
                OR EXISTS(SELECT 1 FROM information_schema.events WHERE event_schema=DATABASE())
                OR EXISTS(SELECT 1 FROM information_schema.triggers WHERE trigger_schema=DATABASE())
            """, cancellationToken: ct));
        if (hasSchema != 0) throw new PdmConflictException("数据库已包含结构对象，已保留原设置。首装存储初始化只适用于空白数据库。");

        if (defaults.Settings.BackupRoot.Length > 0)
        {
            var databaseRoot = await db.ExecuteScalarAsync<string>(new CommandDefinition("SELECT @@datadir", cancellationToken: ct));
            var secretsRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "secrets"));
            StorageBackupPlanner.ValidateDestination(defaults.Settings.BackupRoot,
                [new(databaseRoot!, ["数据库"], true, true), new(secretsRoot, ["密钥"], true, true),
                    new(AppContext.BaseDirectory, ["应用文件"], true, true)]);
        }

        await migrations.RunAsync(ct);
        await using var transaction = await db.BeginTransactionAsync(ct);
        var initialized = await db.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS(SELECT 1 FROM pdm_system_setting WHERE setting_key=@Key)
                OR EXISTS(SELECT 1 FROM pdm_user) OR EXISTS(SELECT 1 FROM project)
            """, new { Key }, transaction, cancellationToken: ct));
        if (initialized != 0) throw new PdmConflictException("数据库已开始使用，已保留现有存储设置。");

        var parameters = new
        {
            Key, defaults.VaultRoot, defaults.ReleaseRoot, defaults.MaterialAttachmentRoot,
            Value = JsonSerializer.Serialize(defaults.Settings with { Version = 1 }, Json),
            Now = clock.GetUtcNow().UtcDateTime
        };
        // The schema migrations insert compatibility roots. Replace them only for this verified fresh database.
        await db.ExecuteAsync(new CommandDefinition("""
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at)
            VALUES('vault_root',@VaultRoot,@Now),('release_root',@ReleaseRoot,@Now),('material_attachment_root',@MaterialAttachmentRoot,@Now)
            ON DUPLICATE KEY UPDATE setting_value=VALUES(setting_value),updated_at=VALUES(updated_at);
            INSERT INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES(@Key,@Value,@Now);
            """, parameters, transaction, cancellationToken: ct));
        await transaction.CommitAsync(ct);
    }

    public async Task<ServerStorageSettings?> ReadAsync(CancellationToken ct)
    {
        if (!IsMySql) return memory;
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        var json = await db.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT setting_value FROM pdm_system_setting WHERE setting_key=@Key", new { Key }, cancellationToken: ct));
        return json is null ? null : JsonSerializer.Deserialize<ServerStorageSettings>(json, Json);
    }

    public async Task<ServerStorageSettings> SaveAsync(ServerStorageSettings value, long expectedVersion, CancellationToken ct)
    {
        value = value with { Version = expectedVersion + 1 };
        if (!IsMySql)
        {
            await gate.WaitAsync(ct);
            try
            {
                if ((memory?.Version ?? 0) != expectedVersion) throw new PdmConflictException("存储设置已被其他管理员修改，请重新加载后保存。");
                return memory = value;
            }
            finally { gate.Release(); }
        }
        await using var db = new MySqlConnection(options.Value.ConnectionString);
        var parameters = new { Key, Value = JsonSerializer.Serialize(value, Json), ExpectedVersion = expectedVersion, Now = clock.GetUtcNow().UtcDateTime };
        var changed = expectedVersion == 0
            ? await db.ExecuteAsync(new CommandDefinition("INSERT IGNORE INTO pdm_system_setting(setting_key,setting_value,updated_at) VALUES(@Key,@Value,@Now)", parameters, cancellationToken: ct))
            : await db.ExecuteAsync(new CommandDefinition("UPDATE pdm_system_setting SET setting_value=@Value,updated_at=@Now WHERE setting_key=@Key AND CAST(JSON_UNQUOTE(JSON_EXTRACT(setting_value,'$.version')) AS UNSIGNED)=@ExpectedVersion", parameters, cancellationToken: ct));
        if (changed != 1) throw new PdmConflictException("存储设置已被其他管理员修改，请重新加载后保存。");
        return value;
    }

    private bool IsMySql => options.Value.Provider.Equals("MySql", StringComparison.OrdinalIgnoreCase);
}
