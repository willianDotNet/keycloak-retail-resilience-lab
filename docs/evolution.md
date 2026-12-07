# Lab Evolution (MVP -> Resilient Operations)

## Phase 1 — MVP (Basic HA Identity)
- Provisioning of the `varejo-constante` realm (`infra/keycloak/realm-export.json`) with `storefront-buyer` and `catalog-operator` clients.
- Execution of 2 Keycloak 26 (Quarkus) instances with PostgreSQL and Nginx Load Balancer in `docker-compose.yml`.
- Protected .NET 10 API (`ProtectedCatalog.Api`) validating JWTs, exposing `/health/live`, `/health/ready`, `/metrics`, and full login, refresh, and `/api/session/logout` flows.

## Phase 2 — Scalability and Observability (HPA + Telemetry)
- Packaging as a Helm Chart (`infra/helm/keycloak-retail/`) with `autoscaling/v2` (`hpa.yaml`), `PodDisruptionBudget` (`pdb.yaml`), and `ServiceMonitor` (`servicemonitor.yaml`).
- OpenTelemetry instrumentation (`ActivitySource` + `Meter`) exporting to `otel-collector`, Prometheus scraping (`:9000/metrics` on Keycloak + `:8080/metrics` on the API), and Grafana dashboard (`keycloak-resilience-dashboard.json`).
- k6 scripts (`login-refresh-load.js` and `chaos-rollout-smoke.js`) to validate p95 latency and error rate under login and token-refresh spikes.

## Phase 3 — Controlled Chaos, Safe Rollout, and Capacity Planning
- `maxUnavailable: 0, maxSurge: 1` strategy combined with `startupProbe`, `readinessProbe`, and `livenessProbe` on management port `:9000`.
- Automated pod-restart simulation (`simulate-pod-restart.sh`) and rollback after configuration failure (`rollout-rollback-demo.sh`).
- *Stale-while-revalidate* grace window in the JWKS provider with explicit *fail-closed* transition verified by deterministic tests in `JwksResilienceTests`.
- Possible next steps for production: HA PostgreSQL with Patroni/RDS Multi-AZ, distributed `ITokenRevocationStore` via Redis, and OIDC Back-Channel Logout across API replicas.
