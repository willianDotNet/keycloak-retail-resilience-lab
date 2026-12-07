# Architectural and Operational Trade-offs

| Decision | Chosen Alternative | Rejected Alternative | Main Trade-off |
| :--- | :--- | :--- | :--- |
| **API token validation** | Locally signed JWT via JWKS + cache with *stale grace* | Synchronous *Token Introspection* against Keycloak on every request | Reduces latency and IdP coupling, but relies on a short access-token window and a revocation store for immediate logout |
| **Behavior after grace window ends** | *Fail-closed* (`401` + `/health/ready` `503`) | Accept expired keys indefinitely (*fail-open*) | Prioritizes security against prolonged use of revoked/compromised keys at the cost of unavailability after `TTL + Grace` |
| **Kubernetes probes** | Separate `/health/live` (process alive) from `/health/ready` (usable JWKS) | Single probe for liveness and readiness | Prevents cascading `CrashLoopBackOff` on the API while Keycloak is restarting |
| **HPA Scale-Down** | `stabilizationWindowSeconds: 180` and gradual removal (`1 pod / 60s`) | Immediate aggressive scale-down | Reduces frequent Infinispan *rebalancing* and GC spikes at the cost of keeping extra replicas for ~3 min after a peak |
| **Lab database** | Single PostgreSQL in the lab with explicit *pool* (`KC_DB_POOL_MAX_SIZE`) | Managed multi-AZ cluster (RDS/Patroni) | Keeps the lab locally reproducible; makes explicit that PostgreSQL is a single point of failure (SPOF) outside production |
| **API session revocation** | `InMemoryTokenRevocationStore` with expiration-based cleanup | Mandatory distributed Redis in the MVP | Simplifies standalone execution and xUnit tests; in multi-replica production requires Redis or a backchannel logout event to all replicas |
