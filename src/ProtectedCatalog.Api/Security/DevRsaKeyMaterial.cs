using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ProtectedCatalog.Api.Configuration;

namespace ProtectedCatalog.Api.Security;

public sealed class DevRsaKeyMaterial : IDisposable
{
    private readonly RSA _rsa;
    private readonly AuthOptions _options;
    private readonly TimeProvider _timeProvider;

    public RsaSecurityKey SigningKey { get; }
    public JsonWebKey PublicJwk { get; }

    public DevRsaKeyMaterial(IOptions<AuthOptions> options, TimeProvider? timeProvider = null)
    {
        _options = options.Value;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _rsa = RSA.Create(2048);
        SigningKey = new RsaSecurityKey(_rsa) { KeyId = _options.DevSigningKeyId };
        PublicJwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(
            new RsaSecurityKey(_rsa.ExportParameters(false)) { KeyId = _options.DevSigningKeyId });
        PublicJwk.Use = JsonWebKeyUseNames.Sig;
        PublicJwk.Alg = SecurityAlgorithms.RsaSha256;
    }

    public string GetJwksJson()
    {
        var jwks = new
        {
            keys = new[]
            {
                new
                {
                    kty = PublicJwk.Kty,
                    use = PublicJwk.Use,
                    alg = PublicJwk.Alg,
                    kid = PublicJwk.Kid,
                    n = PublicJwk.N,
                    e = PublicJwk.E
                }
            }
        };
        return System.Text.Json.JsonSerializer.Serialize(jwks);
    }

    public string IssueToken(
        string subject,
        string email,
        IEnumerable<string> roles,
        int expiresInSeconds = 300,
        string? jti = null,
        string? sessionId = null,
        string? issuerOverride = null,
        string? audienceOverride = null)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var tokenJti = jti ?? Guid.NewGuid().ToString("N");
        var sid = sessionId ?? Guid.NewGuid().ToString("N");

        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, subject),
            new(JwtRegisteredClaimNames.Email, email),
            new(JwtRegisteredClaimNames.Jti, tokenJti),
            new("sid", sid),
            new("realm", "varejo-constante")
        };

        foreach (var role in roles)
        {
            claims.Add(new Claim(ClaimTypes.Role, role));
            claims.Add(new Claim("roles", role));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(claims),
            Issuer = issuerOverride ?? _options.Issuer,
            Audience = audienceOverride ?? _options.Audience,
            NotBefore = expiresInSeconds < 0 ? now.AddSeconds(expiresInSeconds - 60) : now.AddSeconds(-5),
            Expires = now.AddSeconds(expiresInSeconds),
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256)
        };

        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(descriptor);
        return handler.WriteToken(token);
    }

    public void Dispose() => _rsa.Dispose();
}
