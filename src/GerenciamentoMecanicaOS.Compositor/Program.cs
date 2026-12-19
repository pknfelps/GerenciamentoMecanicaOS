using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.OpenApi;
using GerenciamentoMecanicaOS.Compositor;
using GerenciamentoMecanicaOS.Compositor.Reads;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.AddServiceObservability("mecanica-compositor");
await CompositorRuntime.ConfigureAsync(builder.Configuration);
builder.Services.AddHealthChecks()
    .AddCheck<CompositorReadiness>("orders", tags: ["ready"], timeout: TimeSpan.FromSeconds(2));
builder.Services.AddOrderReadClients();
builder.Services.AddScoped<OrderComposition>();
builder.Services.AddCompositorIdentity(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

builder.Services.AddPublicOpenApi(OrderOpenApi.Configure);

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapOrderComposition();
app.MapHealthChecks("/health/startup", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).DisableHttpMetrics();
app.Run();

public partial class Program { }
