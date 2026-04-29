using System.Diagnostics;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SurrealDb.Operator.Extensions;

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
    builder.Services.AddSingleton<IKubernetesCustomObjects, KubernetesCustomObjects>();
    _host = builder.Build();
    _host.StartAsync().GetAwaiter().GetResult();

    Client = _host.Services.GetRequiredService<IKubernetesClient>();
  }

  public void Dispose()
  {
    // Remove test resources before stopping the in-process operator. Some controllers
    // attach finalizers for cross-namespace Velero cleanup, so force-clear them here to
    // keep failed/cancelled integration runs from leaving namespaces in Terminating.
    DeleteVeleroResources();
    DeleteNamespacedCustomResources();

    _host.StopAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    _host.Dispose();
    RunKubectlBestEffort("delete", "namespace", Namespace, "--ignore-not-found", "--wait=false");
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

  private void DeleteNamespacedCustomResources()
  {
    foreach (var resource in new[]
    {
      "backups.surrealdb.io",
      "backupschedules.surrealdb.io",
      "backupdestinations.surrealdb.io",
      "restores.surrealdb.io",
      "surrealdbclusters.surrealdb.io",
    })
    {
      RunKubectlBestEffort(
        "patch", resource, "--all", "--namespace", Namespace,
        "--type", "merge", "-p", "{\"metadata\":{\"finalizers\":[]}}");
      RunKubectlBestEffort(
        "delete", resource, "--all", "--namespace", Namespace,
        "--ignore-not-found", "--wait=false");
    }
  }

  private void DeleteVeleroResources()
  {
    foreach (var (resource, selector) in new[]
    {
      ("backups.velero.io", $"surrealdb.io/backup-namespace={Namespace}"),
      ("schedules.velero.io", $"surrealdb.io/schedule-namespace={Namespace}"),
      ("backupstoragelocations.velero.io", $"surrealdb.io/destination-namespace={Namespace}"),
      ("secrets", $"surrealdb.io/destination-namespace={Namespace}"),
    })
    {
      RunKubectlBestEffort(
        "delete", resource, "--namespace", "velero", "--selector", selector,
        "--ignore-not-found", "--wait=false");
    }
  }

  private static void RunKubectlBestEffort(params string[] args)
  {
    using var p = StartKubectl(args);
    p.WaitForExit();
  }

  private static Process StartKubectl(params string[] args)
  {
    var startInfo = new ProcessStartInfo("kubectl")
    {
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    foreach (var arg in args)
      startInfo.ArgumentList.Add(arg);
    return Process.Start(startInfo)!;
  }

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
