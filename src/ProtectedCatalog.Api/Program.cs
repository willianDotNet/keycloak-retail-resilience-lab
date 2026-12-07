using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using ProtectedCatalog.Api.Configuration;
using ProtectedCatalog.Api.Observability;
using ProtectedCatalog.Api.Security;
using ProtectedCatalog.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection(AuthOptions.SectionName));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<DevRsaKeyMaterial>();
builder.Services.AddSingleton<ITokenRevocationStore, InMemoryTokenRevocationStore>();
builder.Services.AddSingleton<ResilientJwksKeyProvider>();
builder.Services.AddSingleton<CatalogService>();
builder.Services.AddSingleton(sp =>
{
    var jwksProvider = sp.GetRequiredService<ResilientJwksKeyProvider>();
    return new PrometheusMetricsRegistry(() =>
        jwksProvider.GetStatus().State == JwksCacheState.StaleGrace ? 1 : 0);
});

builder.Services.AddHttpClient(ResilientJwksKeyProvider.HttpClientName);

builder.Services.AddOpenTelemetry()
    .ConfigureResource(resource => resource.AddService(
        serviceName: Telemetry.ServiceName,
        serviceVersion: "1.0.0"))
    .WithTracing(tracing =>
    {
        tracing
            .AddSource(Telemetry.ActivitySourceName)
            .AddAspNetCoreInstrumentation(opts =>
            {
                opts.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health/live");
            })
            .AddHttpClientInstrumentation();

        var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            tracing.AddOtlpExporter();
        }
    })
    .WithMetrics(metrics =>
    {
        metrics
            .AddMeter(Telemetry.MeterName)
            .AddAspNetCoreInstrumentation()
            .AddHttpClientInstrumentation();

        var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (!string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            metrics.AddOtlpExporter();
        }
    });

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer();

builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<ResilientJwksKeyProvider, ITokenRevocationStore, IOptionsMonitor<AuthOptions>, TimeProvider>(
        (jwtOptions, jwksProvider, revocationStore, authOptionsMonitor, timeProvider) =>
        {
            var authOpts = authOptionsMonitor.CurrentValue;
            jwtOptions.RequireHttpsMetadata = false;
            jwtOptions.MapInboundClaims = false;

            var validIssuers = new List<string> { authOpts.Issuer };
            validIssuers.AddRange(authOpts.AdditionalValidIssuers);

            var validAudiences = new List<string> { authOpts.Audience };
            validAudiences.AddRange(authOpts.AdditionalValidAudiences);

            jwtOptions.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuerSigningKey = true,
                IssuerSigningKeyResolver = (_, _, kid, _) => jwksProvider.ResolveSigningKeys(kid),
                ValidateIssuer = authOpts.ValidateIssuer,
                ValidIssuers = validIssuers,
                ValidateAudience = authOpts.ValidateAudience,
                ValidAudiences = validAudiences,
                ValidateLifetime = true,
                ClockSkew = TimeSpan.FromSeconds(15),
                RoleClaimType = ClaimTypes.Role,
                NameClaimType = JwtRegisteredClaimNames.Sub,
                LifetimeValidator = (notBefore, expires, _, _) =>
                {
                    var now = timeProvider.GetUtcNow().UtcDateTime;
                    if (notBefore.HasValue && notBefore.Value - TimeSpan.FromSeconds(15) > now)
                    {
                        return false;
                    }
                    if (expires.HasValue && expires.Value + TimeSpan.FromSeconds(15) < now)
                    {
                        return false;
                    }
                    return true;
                }
            };

            jwtOptions.Events = new JwtBearerEvents
            {
                OnMessageReceived = async context =>
                {
                    await jwksProvider.EnsureKeysFreshAsync(context.HttpContext.RequestAborted);
                },
                OnTokenValidated = context =>
                {
                    var principal = context.Principal;
                    var jti = principal?.FindFirstValue(JwtRegisteredClaimNames.Jti)
                        ?? principal?.FindFirstValue("jti");
                    var sid = principal?.FindFirstValue("sid");
                    var jwksState = jwksProvider.GetStatus().State;

                    if (revocationStore.IsRevoked(jti, sid))
                    {
                        Telemetry.AuthValidationsTotal.Add(
                            1,
                            new KeyValuePair<string, object?>("outcome", "revoked"),
                            new KeyValuePair<string, object?>("cache_state", jwksState.ToString()));
                        context.Fail("Token or session has been revoked.");
                        return Task.CompletedTask;
                    }

                    if (principal?.Identity is ClaimsIdentity identity)
                    {
                        EnrichRolesFromClaims(identity);
                    }

                    Telemetry.AuthValidationsTotal.Add(
                        1,
                        new KeyValuePair<string, object?>("outcome", "success"),
                        new KeyValuePair<string, object?>("cache_state", jwksState.ToString()));
                    Activity.Current?.SetTag("auth.jwks_state", jwksState.ToString());
                    return Task.CompletedTask;
                },
                OnAuthenticationFailed = _ =>
                {
                    var jwksState = jwksProvider.GetStatus().State;
                    Telemetry.AuthValidationsTotal.Add(
                        1,
                        new KeyValuePair<string, object?>("outcome", "failed"),
                        new KeyValuePair<string, object?>("cache_state", jwksState.ToString()));
                    return Task.CompletedTask;
                }
            };
        });

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("CatalogReader", policy =>
        policy.RequireAuthenticatedUser()
              .RequireRole("storefront-buyer", "catalog-operator"));

    options.AddPolicy("CatalogOperator", policy =>
        policy.RequireAuthenticatedUser()
              .RequireRole("catalog-operator"));
});

var app = builder.Build();

// Ensure PrometheusMetricsRegistry listener is initialized at startup.
_ = app.Services.GetRequiredService<PrometheusMetricsRegistry>();

app.Use(async (context, next) =>
{
    var startedAt = Stopwatch.GetTimestamp();
    await next();
    var elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
    var route = context.GetEndpoint()?.DisplayName ?? context.Request.Path.Value ?? "/";
    var statusCode = context.Response.StatusCode;

    Telemetry.HttpRequestsTotal.Add(
        1,
        new KeyValuePair<string, object?>("method", context.Request.Method),
        new KeyValuePair<string, object?>("route", route),
        new KeyValuePair<string, object?>("status_code", statusCode));

    Telemetry.RequestDurationMs.Record(
        elapsedMs,
        new KeyValuePair<string, object?>("route", route),
        new KeyValuePair<string, object?>("status_code", statusCode));
});

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health/live", () => Results.Ok(new
{
    status = "live",
    service = "ProtectedCatalog.Api",
    store = "Rede Varejo Constante"
}));

app.MapGet("/health/ready", async (ResilientJwksKeyProvider jwksProvider, CancellationToken ct) =>
{
    await jwksProvider.EnsureKeysFreshAsync(ct);
    var status = jwksProvider.GetStatus();
    var isReady = status.State is JwksCacheState.Fresh or JwksCacheState.StaleGrace;

    var payload = new
    {
        status = isReady ? (status.State == JwksCacheState.StaleGrace ? "degraded_ready" : "ready") : "not_ready",
        jwksState = status.State.ToString(),
        cachedKeyCount = status.CachedKeyCount,
        cacheAgeSeconds = status.CacheAgeSeconds,
        graceRemainingSeconds = status.GraceRemainingSeconds,
        lastError = status.LastError
    };

    return isReady
        ? Results.Ok(payload)
        : Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable);
});

app.MapGet("/metrics", (PrometheusMetricsRegistry registry) =>
    Results.Text(registry.RenderPrometheusText(), "text/plain; version=0.0.4; charset=utf-8"));

app.MapGet("/api/catalog", (
    string? category,
    string? q,
    CatalogService catalog,
    ClaimsPrincipal user,
    ResilientJwksKeyProvider jwksProvider) =>
{
    using var activity = Telemetry.ActivitySource.StartActivity("catalog.list");
    var items = catalog.List(category, q);
    var jwksStatus = jwksProvider.GetStatus();

    return Results.Ok(new
    {
        store = "Rede Varejo Constante",
        subject = user.FindFirstValue(JwtRegisteredClaimNames.Sub) ?? user.Identity?.Name,
        jwksCacheState = jwksStatus.State.ToString(),
        total = items.Count,
        items
    });
}).RequireAuthorization("CatalogReader");

app.MapPut("/api/catalog/{sku}/price", (
    string sku,
    UpdatePriceRequest request,
    CatalogService catalog) =>
{
    if (request.PriceBrl <= 0)
    {
        return Results.BadRequest(new { error = "PriceBrl must be greater than zero." });
    }

    var updated = catalog.UpdatePrice(sku, request.PriceBrl);
    return updated is null
        ? Results.NotFound(new { error = $"SKU '{sku}' not found." })
        : Results.Ok(updated);
}).RequireAuthorization("CatalogOperator");

app.MapGet("/api/session/introspect", (
    ClaimsPrincipal user,
    ResilientJwksKeyProvider jwksProvider,
    ITokenRevocationStore revocationStore) =>
{
    var status = jwksProvider.GetStatus();
    var roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).Distinct(StringComparer.Ordinal).ToArray();

    return Results.Ok(new
    {
        active = true,
        subject = user.FindFirstValue(JwtRegisteredClaimNames.Sub),
        email = user.FindFirstValue(JwtRegisteredClaimNames.Email),
        jti = user.FindFirstValue(JwtRegisteredClaimNames.Jti),
        sessionId = user.FindFirstValue("sid"),
        issuer = user.FindFirstValue(JwtRegisteredClaimNames.Iss),
        roles,
        jwksCacheState = status.State.ToString(),
        jwksGraceRemainingSeconds = status.GraceRemainingSeconds,
        activeRevocationsCount = revocationStore.ActiveRevocationsCount
    });
}).RequireAuthorization();

app.MapPost("/api/session/logout", (
    LogoutRequest? body,
    ClaimsPrincipal user,
    ITokenRevocationStore revocationStore,
    TimeProvider timeProvider) =>
{
    var jti = body?.Jti ?? user.FindFirstValue(JwtRegisteredClaimNames.Jti);
    var sid = body?.SessionId ?? user.FindFirstValue("sid");
    var expClaim = user.FindFirstValue(JwtRegisteredClaimNames.Exp);

    var expiresAt = long.TryParse(expClaim, out var expUnix)
        ? DateTimeOffset.FromUnixTimeSeconds(expUnix).AddMinutes(5)
        : timeProvider.GetUtcNow().AddHours(1);

    if (!string.IsNullOrWhiteSpace(jti))
    {
        revocationStore.RevokeToken(jti, expiresAt);
    }

    if (!string.IsNullOrWhiteSpace(sid))
    {
        revocationStore.RevokeSession(sid, expiresAt);
    }

    Telemetry.TokenRevocationsTotal.Add(1);
    return Results.Ok(new
    {
        revoked = true,
        jti,
        sessionId = sid
    });
}).RequireAuthorization();

app.MapGet("/api/auth/dev-jwks", (
    IOptionsMonitor<AuthOptions> authOpts,
    DevRsaKeyMaterial devKeys) =>
{
    if (!authOpts.CurrentValue.EnableDevAuthEndpoints)
    {
        return Results.NotFound();
    }

    return Results.Text(devKeys.GetJwksJson(), "application/json");
});

app.MapPost("/api/auth/dev-token", (
    DevTokenRequest? request,
    IOptionsMonitor<AuthOptions> authOpts,
    DevRsaKeyMaterial devKeys) =>
{
    if (!authOpts.CurrentValue.EnableDevAuthEndpoints)
    {
        return Results.NotFound();
    }

    var req = request ?? new DevTokenRequest();
    var roles = req.Roles is { Length: > 0 } ? req.Roles : ["storefront-buyer"];
    var token = devKeys.IssueToken(
        subject: req.Subject ?? "buyer-001",
        email: req.Email ?? "comprador@varejoconstante.com.br",
        roles: roles,
        expiresInSeconds: req.ExpiresInSeconds ?? 300,
        jti: req.Jti,
        sessionId: req.SessionId);

    return Results.Ok(new
    {
        access_token = token,
        token_type = "Bearer",
        expires_in = req.ExpiresInSeconds ?? 300,
        roles
    });
});

app.Run();

static void EnrichRolesFromClaims(ClaimsIdentity identity)
{
    var existingRoles = identity.FindAll(ClaimTypes.Role)
        .Select(c => c.Value)
        .ToHashSet(StringComparer.Ordinal);

    foreach (var roleClaim in identity.FindAll("roles").ToList())
    {
        if (existingRoles.Add(roleClaim.Value))
        {
            identity.AddClaim(new Claim(ClaimTypes.Role, roleClaim.Value));
        }
    }

    var realmAccess = identity.FindFirst("realm_access")?.Value;
    if (!string.IsNullOrWhiteSpace(realmAccess))
    {
        try
        {
            using var doc = JsonDocument.Parse(realmAccess);
            if (doc.RootElement.TryGetProperty("roles", out var rolesElement) &&
                rolesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var role in rolesElement.EnumerateArray())
                {
                    var value = role.GetString();
                    if (!string.IsNullOrWhiteSpace(value) && existingRoles.Add(value))
                    {
                        identity.AddClaim(new Claim(ClaimTypes.Role, value));
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore malformed realm_access claim.
        }
    }
}

public sealed record DevTokenRequest(
    string? Subject = null,
    string? Email = null,
    string[]? Roles = null,
    int? ExpiresInSeconds = null,
    string? Jti = null,
    string? SessionId = null);

public sealed record UpdatePriceRequest(decimal PriceBrl);

public sealed record LogoutRequest(string? Jti = null, string? SessionId = null);

public partial class Program;
