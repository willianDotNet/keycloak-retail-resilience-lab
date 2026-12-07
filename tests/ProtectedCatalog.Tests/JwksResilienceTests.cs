using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace ProtectedCatalog.Tests;

public sealed class JwksResilienceTests
{
    [Fact]
    public async Task ResilientJwksCache_ServesGracePeriodDuringIdpOutage_FailsClosedAfterGrace_AndRecovers()
    {
        await using var factory = CatalogApiFactory.CreateRemoteJwks(
            cacheTtlSeconds: 30,
            staleGraceSeconds: 90);

        using var client = factory.CreateClient();

        // Issue a token with 1-hour lifetime so token expiry does not interfere with JWKS TTL/grace testing.
        var tokenResp = await client.PostAsJsonAsync("/api/auth/dev-token", new
        {
            subject = "buyer-resilience",
            roles = new[] { "storefront-buyer" },
            expiresInSeconds = 3600
        });
        tokenResp.EnsureSuccessStatusCode();
        var accessToken = (await tokenResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("access_token").GetString()!;

        // 1. Initial call fetches JWKS successfully -> Fresh (200)
        using (var req1 = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken))
        {
            var resp1 = await client.SendAsync(req1);
            Assert.Equal(HttpStatusCode.OK, resp1.StatusCode);
            var json1 = await resp1.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Fresh", json1.GetProperty("jwksCacheState").GetString());
        }

        var readyFresh = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyFresh.StatusCode);
        Assert.Equal("ready", (await readyFresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        // 2. Simulate Keycloak outage and advance past CacheTtl (30s) into StaleGrace window (+45s)
        Assert.NotNull(factory.JwksHandler);
        factory.JwksHandler!.SimulateOutage = true;
        factory.TimeProvider.Advance(TimeSpan.FromSeconds(45));

        using (var req2 = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken))
        {
            var resp2 = await client.SendAsync(req2);
            Assert.Equal(HttpStatusCode.OK, resp2.StatusCode);
            var json2 = await resp2.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("StaleGrace", json2.GetProperty("jwksCacheState").GetString());
        }

        var readyGrace = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyGrace.StatusCode);
        Assert.Equal("degraded_ready", (await readyGrace.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        var metricsGrace = await client.GetStringAsync("/metrics");
        Assert.Contains("catalog_jwks_stale_grace_active 1", metricsGrace);

        // 3. Advance past StaleGrace window (30s TTL + 90s Grace = 120s total -> advance +80s to 125s)
        factory.TimeProvider.Advance(TimeSpan.FromSeconds(80));

        // Liveness stays 200 while readiness fails closed (503) and API rejects tokens (401)
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);

        var readyExpired = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, readyExpired.StatusCode);
        Assert.Equal("not_ready", (await readyExpired.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        using (var req3 = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken))
        {
            var resp3 = await client.SendAsync(req3);
            Assert.Equal(HttpStatusCode.Unauthorized, resp3.StatusCode);
        }

        // 4. Keycloak recovers -> JWKS refresh succeeds -> back to Fresh (200)
        factory.JwksHandler.SimulateOutage = false;

        var readyRecovered = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, readyRecovered.StatusCode);
        Assert.Equal("ready", (await readyRecovered.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        using (var req4 = CatalogApiFactory.AuthorizedGet("/api/catalog", accessToken))
        {
            var resp4 = await client.SendAsync(req4);
            Assert.Equal(HttpStatusCode.OK, resp4.StatusCode);
            var json4 = await resp4.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Fresh", json4.GetProperty("jwksCacheState").GetString());
        }
    }
}
