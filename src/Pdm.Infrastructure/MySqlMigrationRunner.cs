using System.Security.Cryptography;
using System.Text;
using Dapper;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace Upton.Pdm.Infrastructure;

public sealed class MySqlMigrationRunner(IOptions<PdmDatabaseOptions> options, ILogger<MySqlMigrationRunner> logger, TimeProvider timeProvider)
{
    private const string HistoryTable = "plm_schema_migration";
    private const string LegacyHistoryTable = "pdm_schema_migration";
    private const string ResourcePath = ".Migrations.";
    private static readonly (string Resource, string Version)[] Migrations = typeof(MySqlMigrationRunner).Assembly.GetManifestResourceNames()
        .Where(name => name.Contains(ResourcePath, StringComparison.Ordinal) && name.EndsWith(".sql", StringComparison.OrdinalIgnoreCase))
        .OrderBy(name => name, StringComparer.Ordinal)
        .Select(name => (name, name[(name.LastIndexOf(ResourcePath, StringComparison.Ordinal) + ResourcePath.Length)..^4]))
        .ToArray();

    public static async Task<string?> FindHistoryTableAsync(MySqlConnection connection, CancellationToken cancellationToken = default)
    {
        var tables = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT table_name FROM information_schema.tables WHERE table_schema=DATABASE() AND table_name IN (@Current, @Legacy)",
            new { Current = HistoryTable, Legacy = LegacyHistoryTable }, cancellationToken: cancellationToken))).AsList();
        if (tables.Count == 0) return null;
        if (tables.Count == 1) return string.Equals(tables[0], LegacyHistoryTable, StringComparison.OrdinalIgnoreCase)
            ? LegacyHistoryTable : HistoryTable;

        // Recover the original ledger if an empty counterpart was created externally.
        var currentHasHistory = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            $"SELECT EXISTS(SELECT 1 FROM {HistoryTable})", cancellationToken: cancellationToken));
        var legacyHasHistory = await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
            $"SELECT EXISTS(SELECT 1 FROM {LegacyHistoryTable})", cancellationToken: cancellationToken));
        if (currentHasHistory && legacyHasHistory)
            throw new InvalidOperationException("数据库同时包含两份有记录的迁移台账，请核对历史迁移记录后再启动。");
        return legacyHasHistory ? LegacyHistoryTable : HistoryTable;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        var settings = options.Value;
        if (!settings.RunMigrations || !string.Equals(settings.Provider, "MySql", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // A canceled migration must release its server lock when the connection is disposed.
        var connectionString = new MySqlConnectionStringBuilder(settings.ConnectionString) { Pooling = false, AllowUserVariables = true };
        await using var connection = new MySqlConnection(connectionString.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        // Even CREATE IF NOT EXISTS requests an exclusive metadata lock. Existing installations
        // only need to read this table; avoid blocking startup behind an unrelated open reader.
        var historyTable = await FindHistoryTableAsync(connection, cancellationToken);
        if (historyTable is not null)
        {
            var applied = await ReadAppliedVersionsAsync(connection, historyTable, cancellationToken);
            if (Migrations.All(migration => applied.Contains(migration.Version)))
            {
                settings.MigrationHistoryTable = historyTable;
                return;
            }
        }

        var databaseHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(connection.Database.ToUpperInvariant())));
        var lockName = $"uplm-migration:{databaseHash[..40]}";
        var locked = await connection.ExecuteScalarAsync<int?>(new CommandDefinition(
            "SELECT GET_LOCK(@lockName, 180)", new { lockName }, commandTimeout: 185, cancellationToken: cancellationToken));
        if (locked != 1) throw new InvalidOperationException("等待数据库迁移锁超时，请检查是否有其他实例正在升级数据库。");
        try
        {
            historyTable = await FindHistoryTableAsync(connection, cancellationToken);
            if (historyTable is null)
            {
                historyTable = HistoryTable;
                await connection.ExecuteAsync(new CommandDefinition(
                    $"""
                    CREATE TABLE IF NOT EXISTS {HistoryTable} (
                        version VARCHAR(64) NOT NULL PRIMARY KEY,
                        applied_at DATETIME(6) NOT NULL
                    ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
                    """,
                    cancellationToken: cancellationToken));
            }

            var applied = await ReadAppliedVersionsAsync(connection, historyTable, cancellationToken);
            foreach (var (resource, version) in Migrations)
            {
                if (applied.Contains(version)) continue;

                await using var stream = typeof(MySqlMigrationRunner).Assembly.GetManifestResourceStream(resource)
                    ?? throw new InvalidOperationException($"无法读取迁移资源：{resource}");
                using var reader = new StreamReader(stream);
                var sql = await reader.ReadToEndAsync(cancellationToken);
                await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
                try
                {
                    await connection.ExecuteAsync(new CommandDefinition(sql, transaction: transaction, commandTimeout: 180, cancellationToken: cancellationToken));
                    await connection.ExecuteAsync(new CommandDefinition(
                        $"INSERT INTO {historyTable}(version, applied_at) VALUES (@Version, @AppliedAt)",
                        new { Version = version, AppliedAt = timeProvider.GetUtcNow().UtcDateTime },
                        transaction,
                        cancellationToken: cancellationToken));
                    await transaction.CommitAsync(cancellationToken);
                    logger.LogInformation("Applied PLM database migration {MigrationVersion}", version);
                }
                catch
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }
            settings.MigrationHistoryTable = historyTable;
        }
        finally
        {
            try
            {
                await connection.ExecuteScalarAsync<int?>(new CommandDefinition("SELECT RELEASE_LOCK(@lockName)", new { lockName }, commandTimeout: 5));
            }
            catch (MySqlException exception)
            {
                logger.LogWarning(exception, "无法显式释放数据库迁移锁，将关闭迁移连接。");
            }
        }
    }

    private static async Task<HashSet<string>> ReadAppliedVersionsAsync(MySqlConnection connection, string historyTable, CancellationToken cancellationToken) =>
        (await connection.QueryAsync<string>(new CommandDefinition($"SELECT version FROM {historyTable}", cancellationToken: cancellationToken)))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}
