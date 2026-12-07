# Keycloak Retail Resilience Lab — Rede Varejo Constante

Reproducible laboratory for **high availability, resilience, and capacity engineering for identity** for the fictional online retail network **Rede Varejo Constante**. Shoppers (`storefront-buyer`) and catalog operators (`catalog-operator`) authenticate and consume a protected **.NET 10** API while the environment undergoes pod restarts, temporary IdP unavailability, login/refresh spikes, and rollouts with rollback.

## Why This Project and These Technologies Were Chosen

The challenge of an enterprise IAM system is **remaining secure and predictable under load or failure**, not just displaying a login screen. **Keycloak 26 (Quarkus)** and **PostgreSQL** allow analyzing connection pools, distributed sessions (Infinispan), and token lifecycles; **Kubernetes, Helm, and HPA** materialize real trade-offs around scalability, *PodDisruptionBudget*, and *rolling update/rollback* strategies; **k6, Prometheus, Grafana, and OpenTelemetry** turn perceptions into verifiable metrics for p95 latency, error rate, and graceful degradation. Rather than repeating federation permission modeling, this repository focuses on **operations, troubleshooting, JWKS resilience, and capacity decisions**.

---

## Architecture and Components

- **`src/ProtectedCatalog.Api/`** (.NET 10 Web API):
  - OAuth 2.0/OIDC JWT validation with **`ResilientJwksKeyProvider`**: configurable cache (`JwksCacheTtlSeconds`), *stale-while-revalidate* grace window (`JwksStaleGraceSeconds`) during temporary Keycloak unavailability, and *fail-closed* transition once the grace window expires.
  - Immediate revocation control (`ITokenRevocationStore`) in the `POST /api/session/logout` flow.
  - Endpoints: `/health/live`, `/health/ready`, `/metrics` (Prometheus text exposition format), `/api/catalog`, `/api/catalog/{sku}/price`, `/api/session/introspect`, `/api/session/logout`, plus `/api/auth/dev-token` and `/api/auth/dev-jwks` for standalone/CI testing.
  - OpenTelemetry instrumentation (`ActivitySource` + `Meter`) with OTLP export.
- **`infra/keycloak/realm-export.json`**: Pre-configured `varejo-constante` realm with clients, audience/role mappers, and load-test users.
- **`infra/helm/keycloak-retail/`**: Complete Helm chart (Keycloak 26 Quarkus `Deployment` with Infinispan and probes on port `:9000`, `HPA` v2, `PDB`, headless discovery `Service` + HTTP, `ServiceMonitor`, and `ProtectedCatalog.Api`).
- **`infra/k8s/`**: Scripts `minikube-bootstrap.sh`, `simulate-pod-restart.sh`, and `rollout-rollback-demo.sh`.
- **`infra/observability/`**: Prometheus, OpenTelemetry Collector, and pre-provisioned Grafana dashboard.
- **`load-tests/k6/`**: Spike tests (`login-refresh-load.js`) and continuous probe during chaos/rollout (`chaos-rollout-smoke.js`).
- **`docs/`**: [Architecture and Mermaid diagrams](docs/architecture.md), [ADR-001](docs/adr/001-ha-keycloak-cache-and-jwks-resilience.md), [Trade-offs](docs/trade-offs.md), [Evolution](docs/evolution.md), and [Capacity Report](docs/capacity-report.md).

---

## How to Run

### 1. Standalone Mode & Automated Tests (.NET 10)

Ideal for validating authentication rules, revocation, metrics, and JWKS resilience without depending on Docker:

```bash
dotnet restore keycloak-retail-resilience-lab.slnx
dotnet test keycloak-retail-resilience-lab.slnx
```

To run only the API locally in standalone mode (with `/api/auth/dev-token` and `/api/auth/dev-jwks` active):

```bash
dotnet run --project src/ProtectedCatalog.Api
```

### 2. Full Environment with Docker Compose (2 Keycloak nodes + Nginx + Postgres + API + Observability)

```bash
cp .env.example .env
docker compose up -d --build
```

Services available after startup:
- **Keycloak Cluster (via Nginx LB):** `http://localhost:8080/realms/varejo-constante/.well-known/openid-configuration`
- **ProtectedCatalog.Api:** `http://localhost:5080/health/ready` and `http://localhost:5080/metrics`
- **Prometheus:** `http://localhost:9090`
- **Grafana:** `http://localhost:3000` (default credentials: `admin` / `admin`)

### 3. Load and Chaos Tests with k6

Against the Docker Compose stack (Keycloak + API):

```bash
k6 run load-tests/k6/login-refresh-load.js
k6 run load-tests/k6/chaos-rollout-smoke.js
```

Or against the standalone API (`MODE=dev`):

```bash
k6 run -e MODE=dev -e CATALOG_API_URL=http://localhost:5080 load-tests/k6/login-refresh-load.js
```

### 4. Local Kubernetes Cluster (Minikube + Helm + Controlled Chaos)

```bash
./infra/k8s/minikube-bootstrap.sh
./infra/k8s/simulate-pod-restart.sh
SIMULATE_BROKEN_FLAG=true ./infra/k8s/rollout-rollback-demo.sh
```

---

## Scenarios and Declared Limitations

See the 5 cataloged scenarios in [`samples/resilience-scenarios.json`](samples/resilience-scenarios.json) and the full analysis in [`docs/capacity-report.md`](docs/capacity-report.md):
- The lab **does not promise absolute (100%) availability**: once the JWKS grace window (`JwksCacheTtlSeconds + JwksStaleGraceSeconds`) expires, the API fails closed (`401` / `/health/ready=503`) for security.
- Local PostgreSQL runs as a single instance in Compose/Minikube (an intentional lab SPOF to preserve local reproducibility).
- Local token revocation (`InMemoryTokenRevocationStore`) operates per API instance; multi-replica production environments must attach Redis or *backchannel logout* broadcast.
