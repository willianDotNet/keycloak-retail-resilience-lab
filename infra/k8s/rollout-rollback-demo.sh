#!/usr/bin/env bash
set -euo pipefail

NAMESPACE="${NAMESPACE:-retail-iam}"
DEPLOYMENT="${DEPLOYMENT:-varejo-iam-keycloak-retail-keycloak}"
SIMULATE_BROKEN_FLAG="${SIMULATE_BROKEN_FLAG:-false}"

echo "=== Rolling Update & Rollback Demo ==="
echo "Deployment: ${DEPLOYMENT} in namespace ${NAMESPACE}"

echo "[1/4] Current rollout revision history:"
kubectl -n "${NAMESPACE}" rollout history "deployment/${DEPLOYMENT}"

echo "[2/4] Triggering rolling update (maxUnavailable=0, maxSurge=1)..."
if [ "${SIMULATE_BROKEN_FLAG}" = "true" ]; then
  echo "Injecting misconfigured DB pool max size (-1) to test readiness gate & rollback..."
  kubectl -n "${NAMESPACE}" set env "deployment/${DEPLOYMENT}" KC_DB_POOL_MAX_SIZE=-1
else
  kubectl -n "${NAMESPACE}" set env "deployment/${DEPLOYMENT}" LAB_ROLLOUT_EPOCH="$(date -u +%Y%m%dT%H%M%SZ)"
fi

echo "[3/4] Waiting for rollout (timeout 90s)..."
if ! kubectl -n "${NAMESPACE}" rollout status "deployment/${DEPLOYMENT}" --timeout=90s; then
  echo "Rollout did not become ready within 90s. Executing automated rollback..."
  kubectl -n "${NAMESPACE}" rollout undo "deployment/${DEPLOYMENT}"
  kubectl -n "${NAMESPACE}" rollout status "deployment/${DEPLOYMENT}" --timeout=180s
  echo "Rollback completed cleanly."
  exit 0
fi

echo "[4/4] Rollout succeeded. Demonstrating explicit rollback to previous revision..."
kubectl -n "${NAMESPACE}" rollout undo "deployment/${DEPLOYMENT}"
kubectl -n "${NAMESPACE}" rollout status "deployment/${DEPLOYMENT}" --timeout=180s
echo "Rollback verification finished."
