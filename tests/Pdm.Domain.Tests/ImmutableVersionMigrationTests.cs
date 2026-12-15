using Dapper;
using MySqlConnector;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Domain.Tests;

public sealed class ImmutableVersionMigrationTests
{
    private static async Task<string> ReadMigrationAsync()
    {
        var assembly = typeof(MySqlMigrationRunner).Assembly;
        var name = assembly.GetManifestResourceNames().Single(n =>
            n.EndsWith(".Migrations.002_immutable_document_versions.sql", StringComparison.Ordinal));
        using var reader = new StreamReader(assembly.GetManifestResourceStream(name)!);
        return await reader.ReadToEndAsync();
    }

    [Fact]
    public async Task VersionSchemaIsAddedTogetherAndGuardsAreNeverDropped()
    {
        var sql = await ReadMigrationAsync();
        var firstAlter = sql[sql.IndexOf("ALTER TABLE document_version", StringComparison.Ordinal)..];
        firstAlter = firstAlter[..firstAlter.IndexOf(';')];
        Assert.Equal(9, firstAlter.Split("ADD COLUMN").Length - 1);
        Assert.Equal(3, firstAlter.Split("ADD CONSTRAINT").Length - 1);
        Assert.Equal(2, firstAlter.Split("ADD KEY").Length - 1);
        Assert.Equal(2, sql.Split("CREATE TRIGGER IF NOT EXISTS").Length - 1);
        Assert.DoesNotContain("DROP TRIGGER", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("FOREIGN_KEY_CHECKS", sql, StringComparison.OrdinalIgnoreCase);
    }

    [PrivateRepairMySqlFact]
    public async Task InterruptedUpgradeResumesOnlyOnMatchingStructures()
    {
        var pipe = Environment.GetEnvironmentVariable("UPLM_REPAIR_TEST_PIPE")!;
        var options = new MySqlConnectionStringBuilder
        {
            Server = ".", ConnectionProtocol = MySqlConnectionProtocol.NamedPipe, PipeName = pipe,
            UserID = "root", SslMode = MySqlSslMode.Disabled, AllowUserVariables = true, Pooling = false
        };
        await using var db = new MySqlConnection(options.ConnectionString);
        await db.OpenAsync();
        Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT @@skip_networking"));
        var dir = await db.QuerySingleAsync<string>("SELECT @@datadir");
        Assert.EndsWith($"/tmp/plm-repair-mysql-{pipe[^32..]}/data", dir.Replace('\\', '/').TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        var schema = $"repair_test_versions_{Guid.NewGuid():N}";
        await db.ExecuteAsync($"CREATE DATABASE {schema} CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
        try
        {
            await db.ChangeDatabaseAsync(schema);
            await ExerciseUpgradeAsync(db, await ReadMigrationAsync());
        }
        finally
        {
            await db.ExecuteAsync($"DROP DATABASE {schema}");
        }
    }

    internal static async Task ExerciseUpgradeAsync(MySqlConnection db, string sql)
    {
        await db.ExecuteAsync("""
            CREATE TABLE approval_task (id BINARY(16) PRIMARY KEY);
            CREATE TABLE release_package (id BINARY(16) PRIMARY KEY);
            CREATE TABLE document_version (
                id BINARY(16) PRIMARY KEY, document_id BINARY(16) NOT NULL,
                revision_label VARCHAR(20) NOT NULL, comment VARCHAR(1000), created_at DATETIME(6) NOT NULL
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci;
            INSERT INTO document_version VALUES (UUID_TO_BIN(UUID()),UUID_TO_BIN(UUID()),'R1',NULL,NOW(6));
            """);
        var backfill = sql.IndexOf("UPDATE document_version", StringComparison.Ordinal);
        var secondTrigger = sql.IndexOf("CREATE TRIGGER IF NOT EXISTS document_version_immutable_delete", StringComparison.Ordinal);
        await db.ExecuteAsync(sql[..backfill]);
        await db.ExecuteAsync("""
            UPDATE document_version SET property_snapshot_json = JSON_OBJECT('key',42), electrical_bom_snapshot_json = JSON_ARRAY(7);
            """);
        foreach (var (change, repair) in new[]
        {
            ("DROP COLUMN source_description", "ADD COLUMN source_description VARCHAR(500) NULL AFTER source_version_id"),
            ("MODIFY version_status VARCHAR(29) NOT NULL DEFAULT 'Work'", "MODIFY version_status VARCHAR(30) NOT NULL DEFAULT 'Work'"),
            ("DROP FOREIGN KEY fk_document_version_approval; ALTER TABLE document_version ADD CONSTRAINT fk_document_version_approval FOREIGN KEY (approval_task_id) REFERENCES release_package(id)",
             "DROP FOREIGN KEY fk_document_version_approval; ALTER TABLE document_version ADD CONSTRAINT fk_document_version_approval FOREIGN KEY (approval_task_id) REFERENCES approval_task(id)"),
            ("DROP KEY ix_document_version_created, ADD KEY ix_document_version_created (created_at,document_id)",
             "DROP KEY ix_document_version_created, ADD KEY ix_document_version_created (document_id,created_at)")
        })
        {
            await db.ExecuteAsync($"ALTER TABLE document_version {change}");
            var failure = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync(sql));
            Assert.Contains("002_document_version", failure.Message, StringComparison.Ordinal);
            Assert.Equal(1, await db.QuerySingleAsync<int>("SELECT COUNT(*) FROM document_version WHERE reference_snapshot_json IS NULL"));
            await db.ExecuteAsync($"ALTER TABLE document_version {repair}");
        }

        await db.ExecuteAsync(sql[..secondTrigger]);
        await db.ExecuteAsync(sql);
        await db.ExecuteAsync(sql);
        Assert.Equal(1, await db.QuerySingleAsync<int>("""
            SELECT COUNT(*) FROM document_version WHERE revision_label = 'R1' AND version_status = 'Work'
                AND property_snapshot_json->>'$.key' = '42' AND electrical_bom_snapshot_json->>'$[0]' = '7'
                AND reference_snapshot_json->>'$.kind' = '5' AND JSON_LENGTH(mechanical_bom_snapshot_json) = 0
            """));
        foreach (var change in new[] { "UPDATE document_version SET revision_label='R2'", "DELETE FROM document_version" })
        {
            var failure = await Assert.ThrowsAsync<MySqlException>(() => db.ExecuteAsync(change));
            Assert.Equal("45000", failure.SqlState);
        }
    }
}
