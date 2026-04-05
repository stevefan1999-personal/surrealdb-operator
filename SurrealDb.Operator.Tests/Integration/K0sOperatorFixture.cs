using System.Diagnostics;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Starts the SurrealDB operator in-process against the local k0s cluster.
/// Creates an isolated test namespace scoped to this fixture instance.
/// Uses a synchronous constructor (blocking) because TUnit's PropertyInjectionSourceGenerator
/// throws on IAsyncInitializer when types aren't fully resolved during code generation.
/// </summary>
public sealed class K0sOperatorFixture : IDisposable
{
  private readonly IHost _host;

  public IKubernetesClient Client { get; }

  /// <summary>Unique per-fixture namespace to isolate all created resources.</summary>
  public string Namespace { get; } = $"surrealdb-inttest-{Guid.NewGuid().ToString("N")[..8]}";

  public K0sOperatorFixture()
  {
    EnsureClusterAccessible();
    RunKubectl($"apply -f \"{FindRepositoryFile("deploy/crds/surrealdbcluster-crd.yaml")}\"");
    RunKubectl($"create namespace {Namespace}");

    var builder = Host.CreateApplicationBuilder();
    builder.Services.AddKubernetesOperator().RegisterComponents();
    _host = builder.Build();
    _host.StartAsync().GetAwaiter().GetResult();

    Client = _host.Services.GetRequiredService<IKubernetesClient>();
  }

  public void Dispose()
  {
    _host.StopAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    _host.Dispose();
    try { RunKubectl($"delete namespace {Namespace} --ignore-not-found"); }
    catch { /* best-effort cleanup */ }
  }

  private static void EnsureClusterAccessible()
  {
    using var p = StartProcess("kubectl", "cluster-info");
    p.WaitForExit();
    if (p.ExitCode != 0)
      throw new InvalidOperationException(
        "k0s cluster is not accessible. Ensure k0s is running and kubectl is configured.");
  }

  private static void RunKubectl(string arguments)
  {
    using var p = StartProcess("kubectl", arguments);
    p.WaitForExit();
    if (p.ExitCode != 0)
    {
      var error = p.StandardError.ReadToEnd();
      throw new InvalidOperationException($"kubectl {arguments} failed: {error}");
    }
  }

  private static Process StartProcess(string fileName, string arguments) =>
    Process.Start(new ProcessStartInfo(fileName, arguments)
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
