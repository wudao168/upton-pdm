using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.Json;
using MySqlConnector;

namespace Upton.Pdm.Infrastructure;

public static class PlmConfiguration
{
    private const string DefaultConnection = "Server=127.0.0.1;Port=3308;Database=plm;User ID=plm_app;GuidFormat=Binary16;SslMode=None;Allow User Variables=true;Connection Timeout=5;Default Command Timeout=30";

    public static string? EnvironmentValue(IConfiguration configuration, string name)
    {
        var current = configuration[$"PLM_{name}"];
        return string.IsNullOrWhiteSpace(current) ? configuration[$"PDM_{name}"] : current;
    }

    public static IConfigurationSection GetSection(IConfiguration configuration, string name)
    {
        var current = configuration.GetSection($"Plm:{name}");
        var legacy = configuration.GetSection($"Pdm:{name}");
        var keys = current.AsEnumerable(makePathsRelative: true).Concat(legacy.AsEnumerable(makePathsRelative: true))
            .Select(pair => pair.Key).Distinct(StringComparer.OrdinalIgnoreCase);
        var values = keys.Select(key => new KeyValuePair<string, string?>(
            $"{name}:{key}", GetValue(configuration, $"{current.Path}:{key}", $"{legacy.Path}:{key}")));
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection(name);
    }

    private static bool UsesLegacyDatabaseDefaults(IConfiguration configuration) =>
        string.IsNullOrWhiteSpace(GetValue(configuration, "ConnectionStrings:Plm", "ConnectionStrings:Plm", ignoreShippedConnection: true)) &&
        (!string.IsNullOrWhiteSpace(configuration.GetConnectionString("Pdm")) || UsesLegacyDatabaseCredentials(configuration));

    private static bool UsesLegacyDatabaseCredentials(IConfiguration configuration) =>
        string.IsNullOrWhiteSpace(configuration["PLM_DB_PASSWORD"]) && !string.IsNullOrWhiteSpace(configuration["PDM_DB_PASSWORD"]);

    public static PdmStorageOptions StorageOptions(IConfiguration configuration)
    {
        var options = UsesLegacyDatabaseDefaults(configuration) || UsesLegacyDatabaseCredentials(configuration)
            ? new PdmStorageOptions { UploadTempRoot = @"D:\PDM\Temp\Uploads", ProgramTemplateRoot = @"D:\PDM\ProgramTemplates" }
            : new PdmStorageOptions();
        GetSection(configuration, "Storage").Bind(options);
        return options;
    }

    public static MySqlConnectionStringBuilder DatabaseConnectionFromFile(string path)
    {
        using var configuration = (ConfigurationRoot)new ConfigurationBuilder().AddJsonFile(path).Build();
        return DatabaseConnection(configuration);
    }

    public static MySqlConnectionStringBuilder DatabaseConnection(IConfiguration configuration)
    {
        var connectionString = GetValue(configuration, "ConnectionStrings:Plm", "ConnectionStrings:Pdm", ignoreShippedConnection: true);
        var connection = string.IsNullOrWhiteSpace(connectionString)
            ? new MySqlConnectionStringBuilder(DefaultConnection)
            : new MySqlConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(connectionString) && UsesLegacyDatabaseDefaults(configuration))
        {
            connection.Database = "pdm";
            connection.UserID = "pdm_app";
        }

        // Leave connections available for maintenance and other processes on the local MySQL server.
        if (!connection.ContainsKey("Maximum Pool Size")) connection.MaximumPoolSize = 64;
        var databaseNameOverride = EnvironmentValue(configuration, "DATABASE_NAME");
        if (!string.IsNullOrWhiteSpace(databaseNameOverride))
        {
            if (databaseNameOverride.Any(character => !char.IsLetterOrDigit(character) && character != '_'))
                throw new InvalidOperationException("PLM_DATABASE_NAME 只能包含字母、数字和下划线。");
            connection.Database = databaseNameOverride;
        }
        var databasePassword = EnvironmentValue(configuration, "DB_PASSWORD");
        if (!string.IsNullOrWhiteSpace(databasePassword)) connection.Password = databasePassword;
        return connection;
    }

    private static string? GetValue(IConfiguration configuration, string current, string legacy, bool ignoreShippedConnection = false)
    {
        if (configuration is IConfigurationRoot root)
        {
            // Configuration precedence still applies between sources. A renamed key wins when
            // both names are present in the same source; shipped defaults cannot mask overrides.
            foreach (var provider in root.Providers.Reverse())
            {
                if (provider.TryGet(current, out var value) &&
                    !(ignoreShippedConnection && value == DefaultConnection &&
                      provider is JsonConfigurationProvider { Source.Path: "appsettings.json" })) return value;
                if (legacy != current && provider.TryGet(legacy, out value)) return value;
            }
            return null;
        }
        return configuration[current] ?? configuration[legacy];
    }
}
