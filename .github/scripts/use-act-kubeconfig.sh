#!/usr/bin/env bash
set -euo pipefail

if [[ -z "${KUBECONFIG:-}" ]]; then
  echo "::error::KUBECONFIG is not set. The repository .actrc expects .act/kubeconfig."
  exit 1
fi

if [[ ! -f "$KUBECONFIG" ]]; then
  cat <<MSG
::error::KUBECONFIG '$KUBECONFIG' does not exist.
Create it with:
  mkdir -p .act
  KUBECONFIG=/path/to/local/cluster kubectl config view --raw --flatten > .act/kubeconfig
MSG
  exit 1
fi

chmod 600 "$KUBECONFIG" || true
kubectl cluster-info
kubectl get nodes -o wide
