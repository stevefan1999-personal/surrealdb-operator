#!/usr/bin/env bash
set -euo pipefail

LOCAL_PATH_VERSION="${LOCAL_PATH_VERSION:-v0.0.35}"
LOCAL_PATH_MANIFEST="https://raw.githubusercontent.com/rancher/local-path-provisioner/${LOCAL_PATH_VERSION}/deploy/local-path-storage.yaml"

if kubectl -n kube-system get deployment/local-path-provisioner >/dev/null 2>&1; then
  kubectl -n kube-system rollout status deployment/local-path-provisioner --timeout=2m
elif kubectl -n local-path-storage get deployment/local-path-provisioner >/dev/null 2>&1; then
  kubectl -n local-path-storage rollout status deployment/local-path-provisioner --timeout=2m
else
  kubectl apply -f "$LOCAL_PATH_MANIFEST"
  kubectl -n local-path-storage rollout status deployment/local-path-provisioner --timeout=3m
fi

kubectl annotate storageclass local-path storageclass.kubernetes.io/is-default-class=true --overwrite
kubectl get storageclass
