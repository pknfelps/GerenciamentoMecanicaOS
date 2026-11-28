using GerenciamentoMecanicaOS.Compositor.Reads;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddHealthChecks();
builder.Services.AddOrderReadClients();

var app = builder.Build();
app.MapHealthChecks("/health/live");
app.Run();

public partial class Program { }
