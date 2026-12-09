namespace Upton.Pdm.Api;

public sealed class AuthenticationOptions
{
    public const string DefaultIssuer = "upton-plm";
    public const string DefaultAudience = "upton-plm-clients";
    public const string LegacyIssuer = "upton-pdm";
    public const string LegacyAudience = "upton-pdm-clients";

    public string Issuer { get; set; } = DefaultIssuer;

    public string Audience { get; set; } = DefaultAudience;

    public int TokenLifetimeHours { get; set; } = 8;

    public string SigningKey { get; set; } = string.Empty;
}
