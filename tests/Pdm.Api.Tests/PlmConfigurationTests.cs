using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Upton.Pdm.Api;
using Upton.Pdm.Infrastructure;

namespace Upton.Pdm.Api.Tests;

public sealed class PlmConfigurationTests
{
    [Fact]
    public void DefaultsTargetNewDatabaseAndStorage()
    {
        using var configuration = LoadShippedConfiguration();
        var connection = PlmConfiguration.DatabaseConnection(configuration);
        var storage = PlmConfiguration.StorageOptions(configuration);

        Assert.Equal("plm", connection.Database);
        Assert.Equal("plm_app", connection.UserID);
        Assert.Equal((uint)64, connection.MaximumPoolSize);
        Assert.Equal(new PdmStorageOptions().UploadTempRoot, storage.UploadTempRoot);
        Assert.Equal(new PdmStorageOptions().ProgramTemplateRoot, storage.ProgramTemplateRoot);
    }

    [Fact]
    public void ExistingServiceEnvironmentKeepsDatabaseUserAndStorage()
    {
        using var configuration = LoadShippedConfiguration(new Dictionary<string, string?>
        {
            ["PDM_DB_PASSWORD"] = "legacy-password-for-test"
        });
        var connection = PlmConfiguration.DatabaseConnection(configuration);
        var storage = PlmConfiguration.StorageOptions(configuration);

        Assert.Equal("pdm", connection.Database);
        Assert.Equal("pdm_app", connection.UserID);
        Assert.Equal("legacy-password-for-test", connection.Password);
        Assert.Equal(@"D:\PDM\Temp\Uploads", storage.UploadTempRoot);
        Assert.Equal(@"D:\PDM\ProgramTemplates", storage.ProgramTemplateRoot);
    }

    [Fact]
    public void NewEnvironmentAndConnectionTakePrecedenceAtTheSameLevel()
    {
        using var configuration = LoadShippedConfiguration(new Dictionary<string, string?>
        {
            ["PDM_DB_PASSWORD"] = "legacy-password-for-test",
            ["PLM_DB_PASSWORD"] = "current-password-for-test",
            ["PDM_DATABASE_NAME"] = "old_override",
            ["PLM_DATABASE_NAME"] = "new_override",
            ["ConnectionStrings:Pdm"] = "Server=old.example;Database=old_database;User ID=old_user",
            ["ConnectionStrings:Plm"] = "Server=new.example;Database=new_database;User ID=new_user;Maximum Pool Size=12",
            ["Pdm:Storage:UploadTempRoot"] = @"C:\old-config\uploads",
            ["Plm:Storage:UploadTempRoot"] = @"C:\new-config\uploads",
            ["Pdm:Storage:ProgramTemplateRoot"] = @"C:\old-config\templates"
        });
        var connection = PlmConfiguration.DatabaseConnection(configuration);
        var storage = PlmConfiguration.StorageOptions(configuration);

        Assert.Equal("new.example", connection.Server);
        Assert.Equal("new_override", connection.Database);
        Assert.Equal("new_user", connection.UserID);
        Assert.Equal("current-password-for-test", connection.Password);
        Assert.Equal((uint)12, connection.MaximumPoolSize);
        Assert.Equal(@"C:\new-config\uploads", storage.UploadTempRoot);
        Assert.Equal(@"C:\old-config\templates", storage.ProgramTemplateRoot);
    }

    [Fact]
    public void OldExplicitConnectionAndConfigurationOverrideShippedNewDefaults()
    {
        using var configuration = LoadShippedConfiguration(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Pdm"] = "Server=custom.example;Database=preserved_database;User ID=preserved_user;Password=legacy-password-for-test",
            ["Pdm:Database:Provider"] = "InMemory"
        });
        var connection = PlmConfiguration.DatabaseConnection(configuration);
        Assert.Equal("custom.example", connection.Server);
        Assert.Equal("preserved_database", connection.Database);
        Assert.Equal("preserved_user", connection.UserID);
        Assert.Equal("InMemory", PlmConfiguration.GetSection(configuration, "Database")["Provider"]);
    }

    [Fact]
    public void ExistingServiceKeepsItsStorageDefaultsAfterUpgradeRecordsTheConnection()
    {
        using var configuration = LoadShippedConfiguration(new Dictionary<string, string?>
        {
            ["PDM_DB_PASSWORD"] = "legacy-password-for-test",
            ["ConnectionStrings:Plm"] = "Server=127.0.0.1;Database=pdm;User ID=pdm_app"
        });
        Assert.Equal("pdm", PlmConfiguration.DatabaseConnection(configuration).Database);
        Assert.Equal(@"D:\PDM\Temp\Uploads", PlmConfiguration.StorageOptions(configuration).UploadTempRoot);
    }

    [Theory]
    [InlineData("upton-plm", "upton-plm-clients", HttpStatusCode.OK)]
    [InlineData("upton-pdm", "upton-pdm-clients", HttpStatusCode.OK)]
    [InlineData("upton-plm", "upton-pdm-clients", HttpStatusCode.Unauthorized)]
    [InlineData("upton-pdm", "upton-plm-clients", HttpStatusCode.Unauthorized)]
    public async Task JwtValidationAcceptsCurrentAndLegacyPairs(string issuer, string audience, HttpStatusCode expected)
    {
        await using var factory = new PdmApiFactory();
        using var client = factory.CreateClient();
        var settings = factory.Services.GetRequiredService<IOptions<AuthenticationOptions>>().Value;
        Assert.Equal("upton-plm", settings.Issuer);
        Assert.Equal("upton-plm-clients", settings.Audience);
        var jwt = new JwtSecurityToken(issuer, audience,
            [new(ClaimTypes.Name, "admin"), new(ClaimTypes.Role, "Administrator")], expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: new(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey)), SecurityAlgorithms.HmacSha256));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(jwt));

        using var response = await client.GetAsync("/api/auth/me");
        Assert.Equal(expected, response.StatusCode);
    }

    private static ConfigurationRoot LoadShippedConfiguration(Dictionary<string, string?>? overrides = null) =>
        (ConfigurationRoot)new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory)
            .AddJsonFile("appsettings.json")
            .AddInMemoryCollection(overrides)
            .Build();
}
