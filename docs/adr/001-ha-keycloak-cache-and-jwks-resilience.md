# ADR-001: Distributed Cache in Keycloak and JWKS Grace Window in the Protected API

- **Status:** Accepted
- **Context:** During promotional peaks at Rede Varejo Constante, pod restarts (rolling update, OOM, or node eviction) must not drop active sessions or turn momentary IdP failures into widespread 500 errors on the catalog API.

## Decision

1. **Keycloak 26 in distributed `ispn` mode (`KC_CACHE=ispn`):**
   - In Docker Compose, nodes discover peers via `jdbc-ping` on the shared PostgreSQL database.
   - In Kubernetes (Helm), nodes use a headless service (`clusterIP: None`, `publishNotReadyAddresses: true`) and `DNS_PING` (`-Djgroups.dns.query=...`) to form the Infinispan cluster with a `PodDisruptionBudget` (`minAvailable: 1`) and `maxUnavailable: 0, maxSurge: 1` strategy.
2. **Decoupled JWT validation with *Stale-While-Revalidate* + bounded *Fail-Closed*:**
   - `ResilientJwksKeyProvider` caches JWKS keys for `JwksCacheTtlSeconds` (default 300s).
   - If the JWKS endpoint fails after the TTL expires, the API enters `StaleGrace` for up to `JwksStaleGraceSeconds` (default 900s), returning `200 OK` with `status=degraded_ready` on `/health/ready` and exposing `catalog_jwks_stale_grace_active 1` on `/metrics`.
   - Beyond `TTL + StaleGrace`, the provider enforces **fail-closed**: `/health/ready` returns `503 Service Unavailable` (removing the pod from the Load Balancer without restarting the process via `/health/live`) and `ResolveSigningKeys` returns an empty set (`401 Unauthorized`).
3. ***Single-flight* semaphore on JWKS refresh:**
   - Only one coroutine/request per instance refreshes JWKS when the TTL expires, preventing a *thundering herd* against Keycloak.

## Consequences

- **Positive:** Controlled restarts of a Keycloak pod preserve sessions in the Infinispan cluster, and previously issued tokens remain valid at the API even during a brief IdP outage.
- **Negative / Accepted Risks:**
  - During `StaleGrace`, if an emergency key rotation occurs due to a compromised private key, the old key will still be accepted until the grace window ends (mitigated by reducing `JwksStaleGraceSeconds` or forcing an API restart after emergency rotation).
  - Local revocation (`InMemoryTokenRevocationStore`) is per-pod in the MVP configuration; across multiple API replicas without a shared bus, it requires Redis/backchannel broadcast for immediate cross-pod consistency.
