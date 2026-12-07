using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ProtectedCatalog.Api.Security;

namespace ProtectedCatalog.Tests;

public sealed class MutableTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    private DateTimeOffset _utcNow = initialUtc;

    public override DateTimeOffset GetUtcNow() => _utcNow;

    public void Advance(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

public sealed class StubJwksHttpHandler(Func<string> jwksJsonProvider) : HttpMessageHandler
{
    public bool SimulateOutage { get; set; }
    public int RequestCount { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestCount++;
        if (SimulateOutage)
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            {
                Content = new StringContent("Keycloak pod restarting", Encoding.UTF8, "text/plain")
            });
        }

        var json = jwksJsonProvider();
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
    }
}

public sealed class CatalogApiFactory : WebApplicationFactory<Program>
{
    public MutableTimeProvider TimeProvider { get; } = new(new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero));
    public StubJwksHttpHandler? JwksHandler { get; private set; }

    private readonly bool _useRemoteJwks;
    private readonly int _cacheTtlSeconds;
    private readonly int _staleGraceSeconds;

    public CatalogApiFactory()
        : this(useRemoteJwks: false, cacheTtlSeconds: 30, staleGraceSeconds: 90)
    {
    }

    public static CatalogApiFactory CreateRemoteJwks(int cacheTtlSeconds = 30, int staleGraceSeconds = 90)
        => new(useRemoteJwks: true, cacheTtlSeconds: cacheTtlSeconds, staleGraceSeconds: staleGraceSeconds);

    private CatalogApiFactory(
        bool useRemoteJwks,
        int cacheTtlSeconds,
        int staleGraceSeconds)
    {
        _useRemoteJwks = useRemoteJwks;
        _cacheTtlSeconds = cacheTtlSeconds;
        _staleGraceSeconds = staleGraceSeconds;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            var settings = new Dictionary<string, string?>
            {
                ["Auth:Issuer"] = "http://localhost:8080/realms/varejo-constante",
                ["Auth:Audience"] = "retail-catalog-api",
                ["Auth:JwksEndpoint"] = _useRemoteJwks
                    ? "http://keycloak.test/realms/varejo-constante/protocol/openid-connect/certs"
                    : "",
                ["Auth:JwksCacheTtlSeconds"] = _cacheTtlSeconds.ToString(),
                ["Auth:JwksStaleGraceSeconds"] = _staleGraceSeconds.ToString(),
                ["Auth:IncludeDevKeyInValidation"] = (!_useRemoteJwks).ToString(),
                ["Auth:EnableDevAuthEndpoints"] = "true"
            };
            cfg.AddInMemoryCollection(settings);
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(TimeProvider);

            if (_useRemoteJwks)
            {
                services.AddHttpClient(ResilientJwksKeyProvider.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(sp =>
                    {
                        var devKeys = sp.GetRequiredService<DevRsaKeyMaterial>();
                        JwksHandler = new StubJwksHttpHandler(() => devKeys.GetJwksJson());
                        return JwksHandler;
                    });
            }
        });
    }

    public static HttpRequestMessage AuthorizedGet(string url, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return req;
    }
}
