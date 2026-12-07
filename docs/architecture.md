# Architecture — Rede Varejo Constante (IAM HA & Resilience)

## 1. Topology Overview

The lab models the identity and catalog-protection layer of **Rede Varejo Constante**, separating the identity-issuance plane (Keycloak 26 Quarkus across multiple replicas with Infinispan distributed cache and PostgreSQL) from the data plane (`ProtectedCatalog.Api` in .NET 10 with local JWT validation and a JWKS grace window).

```mermaid
flowchart LR
    Buyers["Shoppers & Operators / k6"] -->|"HTTPS/HTTP :8080 (Login / Refresh)"| LB["Nginx LB / K8s Service"]
    Buyers -->|"Bearer JWT :5080 (Catalog)"| API["ProtectedCatalog.Api (.NET 10)"]

    LB --> KC1["Keycloak 26 Pod 1 (Quarkus)"]
    LB --> KC2["Keycloak 26 Pod 2..N (HPA)"]

    KC1 <-->|"Infinispan / JGroups (:7800)"| KC2
    KC1 -->|"Agroal Pool (JDBC)"| PG[("PostgreSQL 16")]
    KC2 -->|"Agroal Pool (JDBC)"| PG

    API -->|"JWKS Cache + Stale Grace (900s)"| LB
    API -->|"OTLP :4317"| OTEL["OpenTelemetry Collector"]
    API -->|"/metrics"| PROM["Prometheus"]
    KC1 -->|":9000/metrics"| PROM
    KC2 -->|":9000/metrics"| PROM
    PROM --> GRAF["Grafana"]
```

## 2. Resilient JWKS Provider State Machine

`ProtectedCatalog.Api` does not depend synchronously on Keycloak on every authenticated request. Public keys (JWKS) follow a state machine governed by `JwksCacheTtlSeconds` (default `300s`) and `JwksStaleGraceSeconds` (default `900s`):

```mermaid
stateDiagram-v2
    [*] --> Uninitialized
    Uninitialized --> Fresh : JWKS fetched successfully (HTTP 200)
    Uninitialized --> Uninitialized : Initial failure -> /health/ready=503, API=401
    Fresh --> Fresh : Age < CacheTtl (fast local validation)
    Fresh --> Fresh : TTL expired and remote refresh succeeded
    Fresh --> StaleGrace : TTL expired and Keycloak unavailable -> /health/ready=200 (degraded_ready)
    StaleGrace --> Fresh : Keycloak recovered before grace window ended
    StaleGrace --> ExpiredUnavailable : Age > CacheTtl + StaleGrace -> fail-closed
    ExpiredUnavailable --> Fresh : Keycloak recovered and JWKS refreshed
```

## 3. Logout and Immediate Revocation Flow

1. The client sends `POST /api/session/logout` with the current `Bearer` token (or payload `{ "jti": "...", "sessionId": "..." }`).
2. `InMemoryTokenRevocationStore` records `jti` and `sid` until the JWT's original expiration timestamp.
3. On subsequent calls to `/api/catalog` or `/api/session/introspect`, `JwtBearerEvents.OnTokenValidated` queries the revocation store and fails authentication (`401 Unauthorized`), incrementing `catalog_auth_validations_total{outcome="revoked"}`.
4. In parallel, OIDC clients also terminate the SSO session at Keycloak's `/protocol/openid-connect/logout` endpoint.
