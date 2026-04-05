using System.Net;
using k8s.Autorest;
using k8s.Models;
using KubeOps.KubernetesClient;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Crd;
using SurrealDb.Operator.Crd.External;

namespace SurrealDb.Operator.Extensions;

/// <summary>
/// Result returned by TlsReconciler indicating readiness and when to requeue.
/// </summary>
public sealed record TlsReconciliationResult(bool IsReady, TimeSpan RequeueAfter);

/// <summary>
/// Reconciles the cert-manager Certificate CR for a SurrealDbCluster when spec.tls.enabled is true.
/// Supports two modes:
///   - Managed (IssuerRef set): creates/updates a Certificate CR; cert-manager provisions the Secret.
///   - BYO (IssuerRef absent): assumes the TLS Secret is pre-existing; verifies it exists.
/// Populates SurrealDbCluster status conditions (TLSReady) and status.tls in place;
/// the caller is responsible for calling UpdateStatusAsync afterward.
/// </summary>
public static class TlsReconciler
{
  private static readonly TimeSpan WaitingRequeue = TimeSpan.FromSeconds(30);
  private static readonly TimeSpan HealthyRequeue = TimeSpan.FromMinutes(5);

  public static async Task<TlsReconciliationResult> ReconcileTlsAsync(
    IKubernetesClient client,
    SurrealDbCluster cluster,
    ILogger logger,
    CancellationToken ct)
  {
    var ns = cluster.Metadata.NamespaceProperty;
    var name = cluster.Metadata.Name;
    var tlsSpec = cluster.Spec.Tls!;
    var secretName = KubernetesExtensions.GetTlsSecretName(name, tlsSpec);

    // BYO certificate mode: no IssuerRef — just verify the Secret exists.
    if (tlsSpec.IssuerRef == null)
    {
      var secret = await client.GetAsync<V1Secret>(secretName, ns, ct);
      if (secret == null)
      {
        logger.LogWarning("TLS Secret {Namespace}/{Name} not found", ns, secretName);
        SetCondition(cluster, "TLSReady", "False", "SecretNotFound",
          $"TLS Secret '{secretName}' not found. Create it with tls.crt and tls.key.");
        cluster.Status.Tls = new SurrealDbCluster.TlsCertificateStatus { Ready = false };
        return new TlsReconciliationResult(false, WaitingRequeue);
      }
      SetCondition(cluster, "TLSReady", "True", "SecretFound",
        $"TLS Secret '{secretName}' is present.");
      cluster.Status.Tls = new SurrealDbCluster.TlsCertificateStatus { Ready = true };
      return new TlsReconciliationResult(true, HealthyRequeue);
    }

    // Managed mode: create or update the cert-manager Certificate CR.
    var certName = name;
    var dnsNames = tlsSpec.DnsNames ?? [$"{name}-surrealdb.{ns}.svc.cluster.local"];
    var desired = BuildCertificate(certName, ns, secretName, tlsSpec.IssuerRef, dnsNames, cluster);

    try
    {
      var existing = await client.GetAsync<Certificate>(certName, ns, ct);
      if (existing == null)
      {
        await client.CreateAsync(desired, ct);
        logger.LogInformation("Created Certificate {Namespace}/{Name}", ns, certName);
      }
      else if (SpecChanged(existing.Spec, desired.Spec))
      {
        existing.Spec = desired.Spec;
        await client.UpdateAsync(existing, ct);
        logger.LogInformation("Updated Certificate {Namespace}/{Name} spec", ns, certName);
      }
    }
    catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound)
    {
      logger.LogWarning(
        "cert-manager is not installed: cannot manage Certificate {Namespace}/{Name}. " +
        "Install cert-manager to use spec.tls.issuerRef.",
        ns, certName);
      SetCondition(cluster, "TLSReady", "False", "CertManagerNotInstalled",
        "cert-manager CRDs are not installed. Deploy cert-manager before using spec.tls.issuerRef.");
      cluster.Status.Tls = new SurrealDbCluster.TlsCertificateStatus { Ready = false };
      return new TlsReconciliationResult(false, WaitingRequeue);
    }

    var current = await client.GetAsync<Certificate>(certName, ns, ct);
    return BuildResult(cluster, current, secretName);
  }

  private static Certificate BuildCertificate(
    string name,
    string? ns,
    string secretName,
    SurrealDbCluster.IssuerRefSpec issuerRef,
    List<string> dnsNames,
    SurrealDbCluster owner)
  {
    return new Certificate
    {
      Metadata = new V1ObjectMeta
      {
        Name = name,
        NamespaceProperty = ns,
        Labels = new Dictionary<string, string>
        {
          [KubernetesExtensions.ManagedByLabel] = KubernetesExtensions.ManagedByValue,
          [KubernetesExtensions.PartOfLabel] = owner.Metadata.Name,
        },
        OwnerReferences = [KubernetesExtensions.CreateOwnerReference(owner)],
      },
      Spec = new Certificate.CertificateSpec
      {
        SecretName = secretName,
        IssuerRef = new Certificate.CertificateIssuerRef
        {
          Name = issuerRef.Name,
          Kind = issuerRef.Kind,
        },
        DnsNames = dnsNames,
      },
    };
  }

  private static bool SpecChanged(Certificate.CertificateSpec existing, Certificate.CertificateSpec desired) =>
    existing.SecretName != desired.SecretName
    || existing.IssuerRef?.Name != desired.IssuerRef?.Name
    || existing.IssuerRef?.Kind != desired.IssuerRef?.Kind;

  private static TlsReconciliationResult BuildResult(
    SurrealDbCluster cluster, Certificate? current, string secretName)
  {
    if (current == null)
    {
      cluster.Status.Tls = new SurrealDbCluster.TlsCertificateStatus { Ready = false };
      SetCondition(cluster, "TLSReady", "False", "CertificatePending",
        "Certificate CR is being provisioned by cert-manager");
      return new TlsReconciliationResult(false, WaitingRequeue);
    }

    var readyCondition = current.Status?.Conditions?
      .FirstOrDefault(c => c.Type == "Ready");
    var isReady = readyCondition?.Status == "True";

    cluster.Status.Tls = new SurrealDbCluster.TlsCertificateStatus
    {
      Ready = isReady,
      NotAfter = current.Status?.NotAfter,
      RenewalTime = current.Status?.RenewalTime,
    };

    if (!isReady)
    {
      SetCondition(cluster, "TLSReady", "False", "CertificateNotReady",
        readyCondition?.Message ?? "Certificate is not yet ready");
      return new TlsReconciliationResult(false, WaitingRequeue);
    }

    SetCondition(cluster, "TLSReady", "True", "CertificateReady",
      $"TLS certificate is valid and stored in Secret '{secretName}'");
    return new TlsReconciliationResult(true, HealthyRequeue);
  }

  private static void SetCondition(
    SurrealDbCluster cluster, string type, string status, string reason, string message)
  {
    cluster.Status.Conditions ??= [];
    var idx = cluster.Status.Conditions.FindIndex(c => c.Type == type);
    var condition = new V1Condition
    {
      Type = type,
      Status = status,
      Reason = reason,
      Message = message,
      LastTransitionTime = DateTime.UtcNow,
    };
    if (idx >= 0)
      cluster.Status.Conditions[idx] = condition;
    else
      cluster.Status.Conditions.Add(condition);
  }
}
