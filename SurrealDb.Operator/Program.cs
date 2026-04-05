using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services
  .AddKubernetesOperator()
  .RegisterComponents();

using var host = builder.Build();
await host.RunAsync();
