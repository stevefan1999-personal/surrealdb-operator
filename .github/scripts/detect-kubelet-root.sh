#!/usr/bin/env bash
set -euo pipefail

namespace="${KUBELET_DETECT_NAMESPACE:-ci-kubelet-detect}"
pod="${KUBELET_DETECT_POD:-kubelet-root-probe}"
node="${KUBELET_DETECT_NODE:-}"

if [[ -n "${VELERO_KUBELET_ROOT:-}" && "${VELERO_KUBELET_ROOT_TRUST:-false}" == "true" ]]; then
  {
    echo "VELERO_KUBELET_ROOT=${VELERO_KUBELET_ROOT}"
    echo "K3S_KUBELET_ROOT=${VELERO_KUBELET_ROOT}"
  } >> "${GITHUB_ENV:-/dev/null}"
  echo "::warning::Trusting VELERO_KUBELET_ROOT='${VELERO_KUBELET_ROOT}' without probing node pod directories."
  exit 0
fi

kubectl create namespace "$namespace" --dry-run=client -o yaml | kubectl apply -f - >/dev/null
kubectl -n "$namespace" delete pod "$pod" --ignore-not-found --wait=true --timeout=30s >/dev/null 2>&1 || true

if [[ -z "$node" ]]; then
  node="$(kubectl get nodes -o jsonpath='{.items[0].metadata.name}')"
fi

if [[ -z "$node" ]]; then
  echo "::error::Unable to determine a Kubernetes node for kubelet-root detection."
  exit 1
fi

expected_dirs="$(kubectl get pods --all-namespaces \
  --field-selector "spec.nodeName=${node},status.phase=Running" \
  -o json | python3 -c 'import json, sys
pods = json.load(sys.stdin).get("items", [])
for pod in pods:
    metadata = pod.get("metadata", {})
    annotations = metadata.get("annotations") or {}
    print(annotations.get("kubernetes.io/config.mirror") or metadata.get("uid", ""))
'
)"

expected_count="$(printf '%s\n' "$expected_dirs" | sed '/^$/d' | wc -l | tr -d ' ')"
if [[ "$expected_count" == "0" ]]; then
  echo "::error::No running pods were found on node '${node}', cannot validate kubelet pod directories."
  exit 1
fi

candidates=()
add_candidate() {
  local candidate="$1"
  [[ -n "$candidate" ]] || return 0
  local existing
  for existing in "${candidates[@]:-}"; do
    [[ "$existing" == "$candidate" ]] && return 0
  done
  candidates+=("$candidate")
}

add_candidate "${VELERO_KUBELET_ROOT:-}"
add_candidate "${K3S_KUBELET_ROOT:-}"
for candidate in ${VELERO_KUBELET_ROOT_CANDIDATES:-}; do
  add_candidate "$candidate"
done
add_candidate "/var/lib/kubelet"
add_candidate "/var/lib/rancher/k3s/agent/kubelet"
add_candidate "/var/lib/k0s/kubelet"
add_candidate "/var/snap/microk8s/common/var/lib/kubelet"

cat <<YAML | kubectl apply -f - >/dev/null
apiVersion: v1
kind: Pod
metadata:
  name: ${pod}
  namespace: ${namespace}
  labels:
    app.kubernetes.io/name: kubelet-root-probe
spec:
  nodeName: ${node}
  restartPolicy: Never
  tolerations:
    - operator: Exists
  containers:
    - name: probe
      image: busybox:1.36.1
      imagePullPolicy: IfNotPresent
      command: ["sh", "-c", "sleep 600"]
      securityContext:
        allowPrivilegeEscalation: true
        privileged: true
        runAsUser: 0
      volumeMounts:
        - name: host-root
          mountPath: /host
          readOnly: true
  volumes:
    - name: host-root
      hostPath:
        path: /
        type: Directory
YAML

cleanup() {
  kubectl -n "$namespace" delete pod "$pod" --ignore-not-found --wait=false >/dev/null 2>&1 || true
}
trap cleanup EXIT

kubectl -n "$namespace" wait --for=condition=Ready "pod/${pod}" --timeout=90s >/dev/null

candidate_roots="${candidates[*]}"
probe_script='set -eu
selected=""
best_root=""
best_count=0
expected_total=0
for expected in $EXPECTED_DIRS; do
  expected_total=$((expected_total + 1))
done
for root in $CANDIDATE_ROOTS; do
  pods_path="/host${root}/pods"
  if [ ! -d "$pods_path" ]; then
    echo "candidate ${root}: missing ${pods_path}"
    continue
  fi
  matched=0
  missing=""
  for expected in $EXPECTED_DIRS; do
    if [ -d "${pods_path}/${expected}" ]; then
      matched=$((matched + 1))
    else
      missing="${missing} ${expected}"
    fi
  done
  sample=$(find "$pods_path" -mindepth 1 -maxdepth 1 -type d 2>/dev/null | sed "s#.*/##" | head -n 5 | tr "\n" " ")
  echo "candidate ${root}: matched ${matched}/${expected_total}; sample dirs: ${sample}"
  if [ "$matched" -gt "$best_count" ]; then
    best_count="$matched"
    best_root="$root"
  fi
  if [ -z "$missing" ]; then
    selected="$root"
    break
  fi
done
if [ -n "$selected" ]; then
  echo "__VELERO_KUBELET_ROOT=${selected}"
  exit 0
fi
echo "No kubelet root candidate matched all ${expected_total} running pod directories. Best candidate: ${best_root:-none} (${best_count}/${expected_total})."
exit 42
'

set +e
probe_output="$(kubectl -n "$namespace" exec "$pod" -- env \
  EXPECTED_DIRS="$expected_dirs" \
  CANDIDATE_ROOTS="$candidate_roots" \
  sh -c "$probe_script" 2>&1)"
probe_status=$?
set -e
printf '%s\n' "$probe_output"

selected_root="$(printf '%s\n' "$probe_output" | sed -n 's/^__VELERO_KUBELET_ROOT=//p' | tail -n 1)"
if [[ -z "$selected_root" ]]; then
  if [[ -n "${VELERO_KUBELET_ROOT:-}" && "${VELERO_KUBELET_ROOT_TRUST:-false}" == "true" ]]; then
    selected_root="$VELERO_KUBELET_ROOT"
    echo "::warning::Using VELERO_KUBELET_ROOT='${selected_root}' because VELERO_KUBELET_ROOT_TRUST=true, despite probe status ${probe_status}."
  else
    echo "::error::Unable to detect a kubelet root that matches running pod directories on node '${node}'."
    exit "$probe_status"
  fi
fi

if [[ -n "${GITHUB_ENV:-}" ]]; then
  {
    echo "VELERO_KUBELET_ROOT=${selected_root}"
    echo "K3S_KUBELET_ROOT=${selected_root}"
  } >> "$GITHUB_ENV"
fi

echo "Detected kubelet root for Velero node-agent: ${selected_root}"
