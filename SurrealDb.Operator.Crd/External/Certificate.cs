using k8s.Models;
using KubeOps.Abstractions.Entities;
using KubeOps.Abstractions.Entities.Attributes;

namespace SurrealDb.Operator.Crd.External;

/// <summary>
/// Stub type for cert-manager's Certificate CR (cert-manager.io/v1).
/// Only models the fields this operator creates and reads when provisioning TLS.
/// Full spec: https://cert-manager.io/docs/usage/certificate/
/// </summary>
[KubernetesEntity(Group = "cert-manager.io", ApiVersion = "v1", Kind = "Certificate")]
[EntityScope(EntityScope.Namespaced)]
public partial class Certificate : CustomKubernetesEntity<Certificate.CertificateSpec, Certificate.CertificateStatus>
{
  public Certificate()
  {
    ApiVersion = "cert-manager.io/v1";
    Kind = "Certificate";
  }

  public class CertificateSpec
  {
    /// <summary>Name of the Secret that cert-manager will create/update with tls.crt and tls.key.</summary>
    public string SecretName { get; set; } = "";

    /// <summary>Reference to the Issuer or ClusterIssuer that will sign the certificate.</summary>
    public CertificateIssuerRef IssuerRef { get; set; } = new();

    /// <summary>DNS Subject Alternative Names for the certificate.</summary>
    public List<string>? DnsNames { get; set; }

    /// <summary>Certificate validity period in Go duration format (e.g. "2160h" for 90 days).
    /// cert-manager default is 90 days when omitted.</summary>
    public string? Duration { get; set; }

    /// <summary>How long before expiry cert-manager will attempt to renew (e.g. "360h" for 15 days).
    /// Minimum is 5 minutes.</summary>
    public string? RenewBefore { get; set; }
  }

  public class CertificateIssuerRef
  {
    /// <summary>Name of the Issuer or ClusterIssuer.</summary>
    public string Name { get; set; } = "";

    /// <summary>"Issuer" (namespaced) or "ClusterIssuer" (cluster-wide).</summary>
    public string Kind { get; set; } = "ClusterIssuer";

    /// <summary>API group of the issuer. Defaults to "cert-manager.io".</summary>
    public string Group { get; set; } = "cert-manager.io";
  }

  public class CertificateStatus
  {
    /// <summary>Conditions track the readiness and issuance state of the certificate.</summary>
    public List<V1Condition>? Conditions { get; set; }

    /// <summary>Certificate expiration timestamp (RFC 3339).</summary>
    public string? NotAfter { get; set; }

    /// <summary>Scheduled renewal timestamp (RFC 3339).</summary>
    public string? RenewalTime { get; set; }
  }
}
