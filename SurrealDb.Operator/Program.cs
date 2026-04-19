using k8s;
using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services
  .AddKubernetesOperator()
  .RegisterComponents();

builder.Services.AddSingleton<ICustomObjectsOperations>(sp =>
  sp.GetRequiredService<IKubernetes>().CustomObjects);

builder.Services.AddControllers();

var app = builder.Build();

app.UseRouting();
app.MapControllers();

await app.RunAsync();
