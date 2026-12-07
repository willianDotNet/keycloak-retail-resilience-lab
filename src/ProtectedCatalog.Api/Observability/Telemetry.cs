using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace ProtectedCatalog.Api.Observability;

public static class Telemetry
{
    public const string ServiceName = "ProtectedCatalog.Api";
    public const string MeterName = "RedeVarejoConstante.ProtectedCatalog";
    public const string ActivitySourceName = "RedeVarejoConstante.ProtectedCatalog";

    public static readonly ActivitySource ActivitySource = new(ActivitySourceName, "1.0.0");
    public static readonly Meter Meter = new(MeterName, "1.0.0");

    public static readonly Counter<long> HttpRequestsTotal = Meter.CreateCounter<long>(
        "catalog_http_requests_total",
        unit: "{request}",
        description: "Total HTTP requests processed by ProtectedCatalog.Api");

    public static readonly Counter<long> AuthValidationsTotal = Meter.CreateCounter<long>(
        "catalog_auth_validations_total",
        unit: "{validation}",
        description: "Total JWT validation outcomes including JWKS cache state");

    public static readonly Counter<long> JwksRefreshTotal = Meter.CreateCounter<long>(
        "catalog_jwks_refresh_total",
        unit: "{refresh}",
        description: "Total JWKS refresh attempts by outcome");

    public static readonly Counter<long> TokenRevocationsTotal = Meter.CreateCounter<long>(
        "catalog_token_revocations_total",
        unit: "{revocation}",
        description: "Total revoked tokens/sessions registered via logout or backchannel revocation");

    public static readonly Histogram<double> RequestDurationMs = Meter.CreateHistogram<double>(
        "catalog_request_duration_ms",
        unit: "ms",
        description: "HTTP request duration in milliseconds");
}
