using System.Diagnostics;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Starts the SurrealDB operator in-process against the active Kubernetes cluster.
/// Creates an isolated test namespace scoped to this fixture instance.
/// Uses a synchronous constructor (blocking) because TUnit's PropertyInjectionSourceGenerator
/// throws on IAsyncInitializer when types aren't fully resolved during code generation.
/// </summary>
public sealed class KubernetesOperatorFixture : IDisposable
{
  private readonly IHost _host;

  public IKubernetesClient Client { get; }

  /// <summary>Unique per-fixture namespace to isolate all created resources.</summary>
  public string Namespace { get; } = $"surrealdb-inttest-{Guid.NewGuid().ToString("N")[..8]}";

  public KubernetesOperatorFixture()
  {
    EnsureProxyBypass();
    EnsureClusterAccessible();
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/surrealdbcluster-crd.yaml")}\"");
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/backup-destination-crd.yaml")}\"");
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/backup-crd.yaml")}\"");
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/backup-schedule-crd.yaml")}\"");
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/restore-crd.yaml")}\"");
    RunKubectl($"create namespace {Namespace}");

    var builder = Host.CreateApplicationBuilder();
    builder.Services.AddKubernetesOperator().RegisterComponents();
    _host = builder.Build();
    _host.StartAsync().GetAwaiter().GetResult();

    Client = _host.Services.GetRequiredService<IKubernetesClient>();
  }

  public void Dispose()
  {
    // Delete all test CRs while the operator is still running so KubeOps finalizers are
    // processed synchronously. Without this, the namespace gets stuck in Terminating because
    // finalizers on CRs are never removed after the operator stops.
    try
    {
      RunKubectl(
        $"delete surrealdbclusters --all --namespace {Namespace} --wait=true --timeout=30s");
    }
    catch { /* best-effort — may already be gone */ }

    _host.StopAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    _host.Dispose();
    try { RunKubectl($"delete namespace {Namespace} --ignore-not-found"); }
    catch { /* best-effort cleanup */ }
  }

  /// <summary>
  /// .NET HttpClient doesn't support CIDR notation in NO_PROXY.
  /// Extract the K8s API server IP and add it explicitly.
  /// </summary>
  private static void EnsureProxyBypass()
  {
    try
    {
      using var process = StartKubectl("config view --minify -o jsonpath={.clusters[0].cluster.server}");
      process.WaitForExit();
      if (process.ExitCode != 0) return;
      var server = process.StandardOutput.ReadToEnd().Trim();
      if (Uri.TryCreate(server, UriKind.Absolute, out var uri))
      {
        var noProxy = Environment.GetEnvironmentVariable("NO_PROXY") ?? "";
        if (!noProxy.Contains(uri.Host))
          Environment.SetEnvironmentVariable("NO_PROXY", $"{noProxy},{uri.Host}");
      }
    }
    catch { /* best-effort — proxy bypass is advisory */ }
  }

  private static void EnsureClusterAccessible()
  {
    using var p = StartKubectl("cluster-info");
    p.WaitForExit();
    if (p.ExitCode != 0)
      throw new InvalidOperationException(
        "Cluster is not accessible. Ensure `kubectl cluster-info` works or set KUBECONFIG before running integration tests.");
  }

  private static void RunKubectl(string arguments)
  {
    using var p = StartKubectl(arguments);
    p.WaitForExit();
    if (p.ExitCode != 0)
    {
      var error = p.StandardError.ReadToEnd();
      throw new InvalidOperationException($"kubectl {arguments} failed: {error}");
    }
  }

  private static Process StartKubectl(string arguments) =>
    Process.Start(new ProcessStartInfo("kubectl", arguments)
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    })!;

  private static string FindRepositoryFile(string relativePath)
  {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SurrealDb.Operator.slnx")))
      dir = dir.Parent;
    if (dir is null)
      throw new InvalidOperationException("Cannot locate repository root from test assembly path.");
    return Path.Combine(dir.FullName, relativePath);
  }
}
