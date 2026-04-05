# cert-manager Integration Research

## Overview

[cert-manager](https://cert-manager.io/) is a Kubernetes-native certificate management controller
that automates provisioning, renewal, and storage of TLS certificates. It introduces several CRDs
and watches them to fulfil certificate requests from configured issuers.

## CRD Types

### Certificate

The primary user-facing resource. Declares the need for a TLS certificate and where to store it.

```yaml
apiVersion: cert-manager.io/v1
kind: Certificate
metadata:
  name: surrealdb-tls
  namespace: surrealdb
spec:
  secretName: surrealdb-tls-secret   # Secret cert-manager will create/update
  issuerRef:
    name: letsencrypt-prod
    kind: ClusterIssuer              # or "Issuer" for namespaced
  dnsNames:
    - surrealdb.example.com
  duration: 2160h                    # 90 days (Go duration, no "d" suffix)
  renewBefore: 360h                  # renew 15 days before expiry
```

**Status fields:**

| Field | Description |
|-------|-------------|
| `status.conditions` | Array of conditions (Ready, Issuing) |
| `status.notAfter` | Certificate expiration timestamp |
| `status.renewalTime` | Scheduled renewal timestamp |

### Issuer

Namespaced resource defining how to sign certificates. Scoped to a single namespace.

```yaml
apiVersion: cert-manager.io/v1
kind: Issuer
metadata:
  name: selfsigned-issuer
  namespace: surrealdb
spec:
  selfSigned: {}
```

### ClusterIssuer

Cluster-scoped version of `Issuer`. Certificates across any namespace can reference it.
Preferred for shared issuers like Let's Encrypt.

```yaml
apiVersion: cert-manager.io/v1
kind: ClusterIssuer
metadata:
  name: letsencrypt-prod
spec:
  acme:
    server: https://acme-v02.api.letsencrypt.org/directory
    email: admin@example.com
    privateKeySecretRef:
      name: letsencrypt-prod-account-key
    solvers:
      - http01:
          ingress:
            ingressClassName: nginx
```

### CertificateRequest

Low-level resource created automatically by cert-manager when processing a `Certificate`. Operators
and tools should not create these directly; cert-manager manages them internally.

## Issuer Types

| Type | Use Case | Notes |
|------|----------|-------|
| **SelfSigned** | Dev / local testing | No CA needed; browsers will show untrusted warning |
| **CA** | Internal PKI | Operator must provide a CA cert+key in a Secret |
| **ACME** | Public internet (Let's Encrypt) | Requires HTTP01 or DNS01 challenge; needs public DNS |
| **Vault** | Enterprise PKI | Integrates with HashiCorp Vault PKI secrets engine |
| **CyberArk** | Enterprise PKI | Integrates with CyberArk Certificate Manager |

## Integration Pattern: Certificate CR for Service TLS

When the operator creates a `Certificate` CR for a `SurrealDbCluster`, cert-manager:

1. Reads the `Certificate` spec and contacts the referenced issuer.
2. Performs the ACME challenge (or signs directly for SelfSigned/CA issuers).
3. Stores the signed certificate and private key in the named `Secret`:
   - `tls.crt` — PEM certificate chain
   - `tls.key` — PEM private key
   - `ca.crt` — CA certificate (when issuer provides it)
4. Renews the certificate automatically before `renewBefore` deadline.

The SurrealDB pod mounts this Secret as a volume and passes the paths to the `surreal start`
command via `--web-crt` and `--web-key` flags.

### Pod TLS Mount Pattern

```yaml
volumes:
  - name: tls
    secret:
      secretName: surrealdb-tls-secret
containers:
  - name: surrealdb
    args:
      - start
      - --web-crt=/tls/tls.crt
      - --web-key=/tls/tls.key
    volumeMounts:
      - name: tls
        mountPath: /tls
        readOnly: true
```

## Integration Pattern: Ingress Annotations for HTTPS

When using an Ingress controller (nginx, traefik), cert-manager can be triggered by annotations
instead of creating a `Certificate` CR manually:

```yaml
apiVersion: networking.k8s.io/v1
kind: Ingress
metadata:
  annotations:
    cert-manager.io/cluster-issuer: letsencrypt-prod
spec:
  tls:
    - secretName: surrealdb-tls-secret
      hosts:
        - surrealdb.example.com
  rules:
    - host: surrealdb.example.com
      ...
```

cert-manager watches Ingress resources and auto-creates a `Certificate` CR when the annotation is
present. This is the simplest path for Ingress-exposed clusters.

## Operator Design: Two TLS Modes

### Mode 1: cert-manager-managed Certificate (recommended)

The operator creates a `Certificate` CR alongside the `SurrealDbCluster` when
`spec.tls.enabled: true` and `spec.tls.issuerRef` is set.

- cert-manager provisions the Secret automatically.
- The operator mounts the Secret into the SurrealDB Deployment.
- The operator passes `--web-crt` / `--web-key` to the SurrealDB container.

### Mode 2: BYO Secret (pre-existing Secret)

When `spec.tls.enabled: true` and `spec.tls.secretName` is set without an `issuerRef`,
the operator assumes the Secret already exists (user-managed or from another certificate source)
and mounts it directly.

## Relevant SurrealDB Flags

```
surreal start \
  --web-crt /tls/tls.crt \
  --web-key /tls/tls.key \
  ...
```

`--web-crt` and `--web-key` enable HTTPS on the SurrealDB HTTP/WebSocket port.

## References

- [cert-manager Getting Started](https://cert-manager.io/docs/getting-started/)
- [Certificate resource reference](https://cert-manager.io/docs/usage/certificate/)
- [Supported Issuer types](https://cert-manager.io/docs/configuration/)
- [Ingress annotations](https://cert-manager.io/docs/usage/ingress/)
