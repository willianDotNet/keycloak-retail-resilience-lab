#!/usr/bin/env bash
set -euo pipefail

NAMESPACE="${NAMESPACE:-retail-iam}"
LABEL_SELECTOR="${LABEL_SELECTOR:-app.kubernetes.io/component=keycloak}"
WAIT_BETWEEN_CHECKS_SECONDS="${WAIT_BETWEEN_CHECKS_SECONDS:-3}"

echo "=== Controlled Pod Restart Resilience Experiment ==="
echo "Namespace: ${NAMESPACE} | Selector: ${LABEL_SELECTOR}"

PODS=($(kubectl -n "${NAMESPACE}" get pods -l "${LABEL_SELECTOR}" -o jsonpath='{.items[*].metadata.name}'))
if [ "${#PODS[@]}" -lt 2 ]; then
  echo "ERROR: Expected at least 2 Keycloak pods for HA validation, found ${#PODS[@]}."
  exit 1
fi

TARGET_POD="${PODS[0]}"
echo "Active pods before restart: ${PODS[*]}"
echo "Deleting pod '${TARGET_POD}' while PDB (minAvailable=1) and Service endpoints protect traffic..."

kubectl -n "${NAMESPACE}" delete pod "${TARGET_POD}" --wait=false

echo "Polling readiness and endpoint availability..."
for i in $(seq 1 20); do
  READY_COUNT=$(kubectl -n "${NAMESPACE}" get pods -l "${LABEL_SELECTOR}" \
    -o jsonpath='{range .items[*]}{.status.containerStatuses[0].ready}{"\n"}{end}' | grep -c "true" || true)
  echo "  [check ${i}/20] Ready Keycloak pods: ${READY_COUNT}"
  if [ "${READY_COUNT}" -lt 1 ]; then
    echo "CRITICAL: Zero ready pods detected!"
    exit 1
  fi
  sleep "${WAIT_BETWEEN_CHECKS_SECONDS}"
done

kubectl -n "${NAMESPACE}" rollout status deployment -l "${LABEL_SELECTOR}" --timeout=180s
echo "Pod restart recovery completed with >=1 ready replica maintained throughout."
