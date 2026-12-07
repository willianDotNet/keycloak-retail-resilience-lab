using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace ProtectedCatalog.Tests;

public sealed class AuthAndCatalogTests : IClassFixture<CatalogApiFactory>
{
    private readonly CatalogApiFactory _factory;

    public AuthAndCatalogTests(CatalogApiFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task UnauthenticatedCatalogRequest_Returns401()
    {
        using var client = _factory.CreateClient();
        var response = await client.GetAsync("/api/catalog");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ValidBuyerJwt_AccessesCatalogAndIntrospect_ButDeniedOperatorPriceUpdate()
    {
        using var client = _factory.CreateClient();

        var tokenResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "buyer-100",
            email = "cliente@varejoconstante.com.br",
            roles = new[] { "storefront-buyer" },
            expiresInSeconds = 300
        });
        tokenResp.EnsureSuccessStatusCode();
        var tokenPayload = await tokenResp.Content.ReadFromJsonAsync<JsonElement>();
        var accessToken = tokenPayload.GetProperty("access_token").GetString()!;

        using var catalogReq = CatalogApiFactory.AuthorizedGet("/api/catalog?category=Eletr%C3%B4nicos", accessToken);
        var catalogResp = await client.SendAsync(catalogReq);
        Assert.Equal(HttpStatusCode.OK, catalogResp.StatusCode);

        var catalogJson = await catalogResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Rede Varejo Constante", catalogJson.GetProperty("store").GetString());
        Assert.True(catalogJson.GetProperty("total").GetInt32() >= 1);

        using var introspectReq = CatalogApiFactory.AuthorizedGet("/api/session/introspect", accessToken);
        var introspectResp = await client.SendAsync(introspectReq);
        Assert.Equal(HttpStatusCode.OK, introspectResp.StatusCode);
        var introspectJson = await introspectResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(introspectJson.GetProperty("active").GetBoolean());
        Assert.Equal("buyer-100", introspectJson.GetProperty("subject").GetString());

        using var priceReq = new HttpRequestMessage(HttpMethod.Put, "/api/catalog/RVC-ELEC-001/price")
        {
            Content = JsonContent.Create(new { priceBrl = 2599.90m })
        };
        priceReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var priceResp = await client.SendAsync(priceReq);
        Assert.Equal(HttpStatusCode.Forbidden, priceResp.StatusCode);
    }

    [Fact]
    public async Task ExpiredAndTamperedTokens_AreRejectedWith401()
    {
        using var client = _factory.CreateClient();

        // Expired token
        var expiredResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "buyer-expired",
            roles = new[] { "storefront-buyer" },
            expiresInSeconds = -120
        });
        expiredResp.EnsureSuccessStatusCode();
        var expiredToken = (await expiredResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        using var expiredReq = CatalogApiFactory.AuthorizedGet("/api/catalog", expiredToken);
        var expiredCatalogResp = await client.SendAsync(expiredReq);
        Assert.Equal(HttpStatusCode.Unauthorized, expiredCatalogResp.StatusCode);

        // Tampered token signature
        var validResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "buyer-valid",
            roles = new[] { "storefront-buyer" },
            expiresInSeconds = 300
        });
        var validToken = (await validResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;
        var parts = validToken.Split('.');
        var tamperedSig = parts[2][..^4] + "XXXX";
        var tamperedToken = $"{parts[0]}.{parts[1]}.{tamperedSig}";

        using var tamperedReq = CatalogApiFactory.AuthorizedGet("/api/catalog", tamperedToken);
        var tamperedCatalogResp = await client.SendAsync(tamperedReq);
        Assert.Equal(HttpStatusCode.Unauthorized, tamperedCatalogResp.StatusCode);
    }

    [Fact]
    public async Task RevokedTokenAfterLogout_IsRejectedWith401()
    {
        using var client = _factory.CreateClient();

        var tokenResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "operator-01",
            roles = new[] { "catalog-operator" },
            expiresInSeconds = 300
        });
        tokenResp.EnsureSuccessStatusCode();
        var accessToken = (await tokenResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        // Works before logout
        using var beforeReq = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(beforeReq)).StatusCode);

        // Logout revokes token/session
        using var logoutReq = new HttpRequestMessage(HttpMethod.Post, "/api/session/logout");
        logoutReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var logoutResp = await client.SendAsync(logoutReq);
        Assert.Equal(HttpStatusCode.OK, logoutResp.StatusCode);

        // Rejected immediately after logout
        using var afterReq = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(afterReq)).StatusCode);
    }

    [Fact]
    public async Task ValidOperatorJwt_CanUpdateCatalogPrice()
    {
        using var client = _factory.CreateClient();

        var tokenResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "operator-02",
            email = "operador@varejoconstante.com.br",
            roles = new[] { "catalog-operator" },
            expiresInSeconds = 300
        });
        tokenResp.EnsureSuccessStatusCode();
        var accessToken = (await tokenResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        using var priceReq = new HttpRequestMessage(HttpMethod.Put, "/api/catalog/RVC-ELEC-001/price")
        {
            Content = JsonContent.Create(new { priceBrl = 2499.90m })
        };
        priceReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        var priceResp = await client.SendAsync(priceReq);
        Assert.Equal(HttpStatusCode.OK, priceResp.StatusCode);

        var updatedJson = await priceResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2499.90m, updatedJson.GetProperty("priceBrl").GetDecimal());
    }

    [Fact]
    public async Task HealthAndPrometheusMetricsEndpoints_ReturnExpectedFormat()
    {
        using var client = _factory.CreateClient();

        var live = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, live.StatusCode);

        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);

        // Trigger at least one API request so counters/histograms are populated
        _ = await client.GetAsync("/api/catalog");

        var metricsResp = await client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, metricsResp.StatusCode);
        var metricsText = await metricsResp.Content.ReadAsStringAsync();

        Assert.Contains("catalog_http_requests_total", metricsText);
        Assert.Contains("catalog_request_duration_ms_bucket", metricsText);
        Assert.Contains("catalog_jwks_stale_grace_active", metricsText);
    }
}
