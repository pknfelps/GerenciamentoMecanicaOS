using GerenciamentoMecanica.OpenApi;
using GerenciamentoMecanicaOS.Compositor;
using GerenciamentoMecanicaOS.Compositor.Reads;
using System.Text.Json;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddOrderReadClients();
builder.Services.AddScoped<OrderComposition>();
builder.Services.AddCompositorIdentity(builder.Configuration);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);

builder.Services.AddPublicOpenApi();

var app = builder.Build();
app.UseAuthentication();
app.UseAuthorization();
app.MapOrderComposition();
app.MapHealthChecks("/health/live");
app.Run();

public partial class Program { }
