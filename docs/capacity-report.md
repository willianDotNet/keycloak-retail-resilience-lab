# Capacity Report, Sizing, and Declared Limitations

> **Transparency notice:** This document explicitly separates **behaviors verified via the automated test suite**, **analytical sizing formulas**, and **synthetic reference targets for local execution in Docker/Minikube**. No distributed system guarantees 100% absolute availability.

---

## 1. Directly Verified Evidence (xUnit Suite)

Executed via `dotnet test keycloak-retail-resilience-lab.slnx` (7 tests in `ProtectedCatalog.Tests`, `WebApplicationFactory<Program>` with `MutableTimeProvider` and `StubJwksHttpHandler`):

- **Authorization and RBAC:** `401` without token, `200` on `/api/catalog` and `/api/session/introspect` for `storefront-buyer`, `403` for `storefront-buyer` on `PUT /api/catalog/{sku}/price`, and `200` for `catalog-operator`.
- **Cryptographic and temporal rejection:** Expired tokens (`exp < now - clockSkew`) and tokens with tampered signatures return `401 Unauthorized`.
- **Logout / Revocation:** After `POST /api/session/logout`, `jti`/`sid` is immediately invalidated and subsequent calls with the same token return `401`.
- **IdP outage survival (JWKS Grace Window):** With `JwksCacheTtlSeconds=30` and `JwksStaleGraceSeconds=90`, after an HTTP `503` failure from the JWKS endpoint at `t=45s`, `ProtectedCatalog.Api` keeps `/api/catalog` at `200 OK` (`jwksCacheState="StaleGrace"`), `/health/ready` at `200 OK` (`status="degraded_ready"`), and `catalog_jwks_stale_grace_active 1` on `/metrics`.
- **Fail-Closed after grace expiration:** Beyond `30s + 90s = 120s` (`t=125s`) with the IdP still down, `/health/ready` transitions to `503 Service Unavailable` (`not_ready`), `/api/catalog` returns `401 Unauthorized`, and `/health/live` remains `200 OK` (preventing *CrashLoopBackOff*).
- **Automatic recovery:** As soon as the JWKS endpoint returns `200 OK` again, `/health/ready` returns to `ready` and `/api/catalog` returns to the `Fresh` state.

---

## 2. Analytical Capacity Model (PostgreSQL Connections and HPA)

### 2.1 Sizing the Agroal Pool vs. PostgreSQL `max_connections`

The most common operational mistake when enabling HPA on Keycloak clusters is exhausting PostgreSQL connections during *scale-out* spikes. The safe minimum database quota must satisfy:

$$\text{PG\_max\_connections} \ge (R_{\max} \times P_{\max}) + C_{\text{admin}} + C_{\text{migrations}}$$

Where for the profile configured in `infra/helm/keycloak-retail/values.yaml`:
- $R_{\max} = 6$ (maximum replicas in `hpa.yaml`)
- $P_{\max} = 30$ (`KC_DB_POOL_MAX_SIZE`)
- $C_{\text{admin}} + C_{\text{migrations}} = 20$ (reserves for `psql`, monitoring, `pg_stat_activity`, and jobs)

Result:

$$6 \times 30 + 20 = 200 \text{ minimum connections in PostgreSQL}$$

For local `docker-compose.yml` (2 fixed nodes, `KC_DB_POOL_MAX_SIZE=25`), the ceiling consumed by Keycloak is `2 × 25 = 50` connections, below PostgreSQL 16's default of `100`.

### 2.2 Infinispan Session Memory and Replicas

- With `KC_CACHE=ispn` and 2 distributed cache *owners* (`remoteCacheOwners: 2`), each active SSO session is replicated across two pods.
- Conservative baseline estimate for initial heap sizing: ~2 KB to 4 KB per active session (including offline tokens/average claims), plus ~450 MB of JVM/Quarkus *baseline*. With `limits.memory: 1536Mi` (`values.yaml`), capping the heap (`-XX:MaxRAMPercentage=65.0`) is recommended to preserve native memory for Netty/JGroups and avoid `OOMKilled`.

---

## 3. Synthetic Load Targets (k6 — To Validate in Local Environment)

The scripts in `load-tests/k6/` define the following SLO *budgets* for local synthetic tests (they do not represent measurements from a production cluster):

| Metric / Scenario | Threshold configured in k6 | Objective |
| :--- | :--- | :--- |
| `login_duration_ms` (`p95`) | `< 450 ms` | Avoid password-hashing saturation (Argon2/PBKDF2) under ramp-up to 40 RPS |
| `refresh_duration_ms` (`p95`) | `< 300 ms` | Ensure refresh token rotation without excessive queuing in PostgreSQL/Infinispan |
| `catalog_duration_ms` (`p95`) | `< 150 ms` | Validate that local JWT verification via in-memory JWKS does not degrade the catalog |
| `http_req_failed` | `< 2%` (`< 1%` on `auth_error_rate`) | Verify that *rolling updates* and single-pod restarts maintain continuity within the error budget |
| `chaos_probe_failures` | `< 5%` | Measure maximum tolerated impact during `simulate-pod-restart.sh` |

---

## 4. Declared Limitations

1. **No promise of absolute availability:** The lab reduces unavailability windows, but simultaneous outages of all Keycloak replicas lasting longer than `JwksCacheTtlSeconds + JwksStaleGraceSeconds` intentionally lead to *fail-closed* behavior.
2. **Single PostgreSQL in the lab environment:** Both `docker-compose.yml` and `minikube-bootstrap.sh` run only 1 PostgreSQL instance. Real database failover would require Patroni, CloudNativePG, or a managed multi-AZ service.
3. **Per-instance local revocation in the API:** `InMemoryTokenRevocationStore` holds `jti`/`sid` revocations in memory per pod. In multi-replica architectures without Redis/pub-sub, a logout processed on replica A does not immediately invalidate the JWT on replica B until the access token naturally expires (or a distributed store is adopted).
4. **Local synthetic traffic:** The k6 scripts use the `password` grant (`directAccessGrantsEnabled`) to simulate automated shopper traffic under load; real web applications should use Authorization Code + PKCE.
