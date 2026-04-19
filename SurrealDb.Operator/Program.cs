using KubeOps.Operator;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SurrealDb.Operator.Extensions;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.SetMinimumLevel(LogLevel.Information);

builder.Services
  .AddKubernetesOperator()
  .RegisterComponents();

builder.Services.AddSingleton<IKubernetesCustomObjects, KubernetesCustomObjects>();

builder.Services.AddControllers();

var app = builder.Build();

app.UseRouting();
app.MapControllers();

await app.RunAsync();
