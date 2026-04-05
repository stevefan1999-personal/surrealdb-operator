using System.Diagnostics;
using k8s.Models;
using KubeOps.KubernetesClient;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace SurrealDb.Operator.Tests.Integration;

/// <summary>
/// Shared state for integration tests running the operator in-process against local k0s.
/// Lifecycle managed via [Before(Class)] / [After(Class)] in the test class.
/// </summary>
public sealed class K0sOperatorFixture
{
  private IHost? _host;

  public IKubernetesClient Client { get; private set; } = null!;
  public string Namespace { get; } = $"surrealdb-inttest-{Guid.NewGuid().ToString("N")[..8]}";

  public async Task StartAsync()
  {
    EnsureClusterAccessible();
    await InstallCrdAsync();
    await RunKubectlAsync($"create namespace {Namespace}");

    var builder = Host.CreateApplicationBuilder();
    builder.Services.AddKubernetesOperator().RegisterComponents();
    _host = builder.Build();
    await _host.StartAsync();

    Client = _host.Services.GetRequiredService<IKubernetesClient>();
  }

  public async Task StopAsync()
  {
    if (_host is not null)
    {
      await _host.StopAsync(TimeSpan.FromSeconds(10));
      _host.Dispose();
    }

    try { await RunKubectlAsync($"delete namespace {Namespace} --ignore-not-found"); }
    catch { /* best-effort cleanup */ }
  }

  private static void EnsureClusterAccessible()
  {
    using var process = StartProcess("kubectl", "cluster-info");
    process.WaitForExit();
    if (process.ExitCode != 0)
      throw new InvalidOperationException(
        "k0s cluster is not accessible. Ensure k0s is running and kubectl is configured.");
  }

  private static async Task InstallCrdAsync()
  {
    var crdPath = FindRepositoryFile("deploy/crds/surrealdbcluster-crd.yaml");
    await RunKubectlAsync($"apply -f \"{crdPath}\"");
  }

  private static async Task RunKubectlAsync(string arguments)
  {
    using var process = StartProcess("kubectl", arguments);
    await process.WaitForExitAsync();
    if (process.ExitCode != 0)
    {
      var error = await process.StandardError.ReadToEndAsync();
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
