namespace ProtectedCatalog.Api.Configuration;

public sealed class AuthOptions
{
    public const string SectionName = "Auth";

    public string Issuer { get; set; } = "http://localhost:8080/realms/varejo-constante";

    public string[] AdditionalValidIssuers { get; set; } =
    [
        "http://keycloak:8080/realms/varejo-constante",
        "http://nginx:8080/realms/varejo-constante",
        "https://auth.varejoconstante.local/realms/varejo-constante"
    ];

    public string Audience { get; set; } = "retail-catalog-api";

    public string[] AdditionalValidAudiences { get; set; } =
    [
        "storefront-buyer",
        "catalog-operator",
        "account"
    ];

    public string? JwksEndpoint { get; set; } = "http://keycloak:8080/realms/varejo-constante/protocol/openid-connect/certs";

    public int JwksCacheTtlSeconds { get; set; } = 300;

    public int JwksStaleGraceSeconds { get; set; } = 900;

    public int JwksFetchTimeoutSeconds { get; set; } = 3;

    public bool EnableDevAuthEndpoints { get; set; } = true;

    public bool IncludeDevKeyInValidation { get; set; } = true;

    public string DevSigningKeyId { get; set; } = "retail-dev-key-1";

    public bool ValidateAudience { get; set; } = true;

    public bool ValidateIssuer { get; set; } = true;
}
