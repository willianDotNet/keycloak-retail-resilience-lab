#!/usr/bin/env bash
set -euo pipefail

NAMESPACE="${NAMESPACE:-retail-iam}"
RELEASE_NAME="${RELEASE_NAME:-varejo-iam}"
CHART_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../helm/keycloak-retail" && pwd)"
ROOT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"

echo "[1/5] Starting Minikube with metrics-server and ingress addons..."
minikube status >/dev/null 2>&1 || minikube start --cpus=4 --memory=6144 --driver=docker
minikube addons enable metrics-server
minikube addons enable ingress

echo "[2/5] Creating namespace '${NAMESPACE}' and secrets..."
kubectl create namespace "${NAMESPACE}" --dry-run=client -o yaml | kubectl apply -f -

kubectl -n "${NAMESPACE}" create secret generic keycloak-db-secret \
  --from-literal=password="${KC_DB_PASSWORD:-keycloak_retail_secret}" \
  --dry-run=client -o yaml | kubectl apply -f -

kubectl -n "${NAMESPACE}" create secret generic keycloak-admin-secret \
  --from-literal=password="${KC_ADMIN_PASSWORD:-admin_retail_secret}" \
  --dry-run=client -o yaml | kubectl apply -f -

echo "[3/5] Building ProtectedCatalog.Api image inside Minikube Docker daemon..."
eval "$(minikube docker-env)"
docker build -t rede-varejo/protected-catalog-api:1.0.0 -f "${ROOT_DIR}/src/ProtectedCatalog.Api/Dockerfile" "${ROOT_DIR}"

echo "[4/5] Deploying PostgreSQL single-instance lab dependency..."
kubectl -n "${NAMESPACE}" apply -f - <<'EOF'
apiVersion: apps/v1
kind: StatefulSet
metadata:
  name: postgres-retail
spec:
  serviceName: postgres-retail
  replicas: 1
  selector:
    matchLabels:
      app: postgres-retail
  template:
    metadata:
      labels:
        app: postgres-retail
    spec:
      containers:
        - name: postgres
          image: postgres:16-alpine
          ports:
            - containerPort: 5432
          env:
            - name: POSTGRES_DB
              value: keycloak
            - name: POSTGRES_USER
              value: keycloak
            - name: POSTGRES_PASSWORD
              valueFrom:
                secretKeyRef:
                  name: keycloak-db-secret
                  key: password
          readinessProbe:
            exec:
              command: ["pg_isready", "-U", "keycloak"]
            initialDelaySeconds: 5
            periodSeconds: 5
---
apiVersion: v1
kind: Service
metadata:
  name: postgres-retail
spec:
  ports:
    - port: 5432
      targetPort: 5432
  selector:
    app: postgres-retail
EOF

echo "[5/5] Installing/upgrading Helm chart '${RELEASE_NAME}'..."
helm upgrade --install "${RELEASE_NAME}" "${CHART_DIR}" \
  --namespace "${NAMESPACE}" \
  --wait --timeout 5m

kubectl -n "${NAMESPACE}" get pods,svc,hpa,pdb
