using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.OpenApi;
using GerenciamentoMecanicaOS.Infrastructure.Authentication;
using GerenciamentoMecanicaOS.Infrastructure.Configuration;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using GerenciamentoMecanicaOS.Infrastructure.Observability;
using GerenciamentoMecanica.Authentication;
using GerenciamentoMecanica.Transport;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using System.Text;

var resumeOutbox = args is ["--resume-outbox", ..];
var builder = WebApplication.CreateBuilder(resumeOutbox ? [] : args);
builder.Logging.AddJsonConsole(options => options.IncludeScopes = true);
var configuration = builder.Configuration;
if (resumeOutbox)
{
    Environment.ExitCode = await OutboxRegistration.ResumeAsync(args, configuration);
    return;
}
builder.AddServiceObservability("mecanica-os");
await AwsRuntimeSecrets.ConfigureAsync(configuration);
var connection = configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
var issuer = configuration["Jwt:Issuer"] ?? throw new InvalidOperationException("JWT issuer not configured.");
var audience = configuration["Jwt:Audience"] ?? throw new InvalidOperationException("JWT audience not configured.");
var key = configuration["Jwt:Key"];
if (key is null || key.Length < 32)
    throw new InvalidOperationException("JWT signing key must contain at least 32 characters.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.Events = new JwtBearerEvents { OnTokenValidated = GatewayUserIdentity.ApplyAsync };
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidateAudience = true,
        ValidateLifetime = true,
        ValidateIssuerSigningKey = true,
        ValidIssuer = issuer,
        ValidAudience = audience,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)),
        ClockSkew = TimeSpan.Zero
    };
});
builder.Services.AddWorkloadAuthorization();
builder.Services.AddControllers();
builder.Services.AddHealthChecks()
    .AddCheck<OrderDatabaseHealthCheck>("postgresql", tags: ["ready"], timeout: TimeSpan.FromSeconds(2));
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
builder.Services.AddOutbox(configuration);
builder.Services.AddInbox(configuration);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMetrics();
builder.Services.AddSingleton<OrderBusinessTelemetry>();
builder.Services.AddScoped<PostgreSqlOrderStore>();
builder.Services.AddScoped<IOrderStore>(services => services.GetRequiredService<PostgreSqlOrderStore>());
builder.Services.AddScoped<OrdersService>();
builder.Services.AddSingleton<UnavailableOrderDependencies>();
var catalogStockUrl = configuration["CatalogStock:BaseUrl"];
var catalogStockTokenFile = configuration["CatalogStock:ServiceAccountTokenFile"];
if (string.IsNullOrWhiteSpace(catalogStockUrl) && string.IsNullOrWhiteSpace(catalogStockTokenFile))
{
    builder.Services.AddSingleton<IReservations>(services => services.GetRequiredService<UnavailableOrderDependencies>());
}
else
{
    if (!Uri.TryCreate(catalogStockUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
        string.IsNullOrWhiteSpace(catalogStockTokenFile) || !Path.IsPathFullyQualified(catalogStockTokenFile))
        throw new InvalidOperationException("Catálogo e Estoque exige URL base HTTPS e caminho absoluto do token de ServiceAccount.");

    builder.Services.AddHttpClient(CatalogStockHttpClient.ClientName, http =>
    {
        http.BaseAddress = uri;
        http.Timeout = TimeSpan.FromSeconds(2);
    })
        .RedactLoggedHeaders(_ => true)
        .ConfigurePrimaryHttpMessageHandler(() => InternalServiceTransport.Create(configuration))
        .AddTypedClient<IReservations>((http, _) => new CatalogStockHttpClient(http, catalogStockTokenFile));
}

var attendanceUrl = configuration["Attendance:BaseUrl"];
var attendanceTokenFile = configuration["Attendance:ServiceAccountTokenFile"];
if (string.IsNullOrWhiteSpace(attendanceUrl) && string.IsNullOrWhiteSpace(attendanceTokenFile))
{
    builder.Services.AddSingleton<IAttendance>(services => services.GetRequiredService<UnavailableOrderDependencies>());
}
else
{
    if (!Uri.TryCreate(attendanceUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
        uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 ||
        string.IsNullOrWhiteSpace(attendanceTokenFile) || !Path.IsPathFullyQualified(attendanceTokenFile))
        throw new InvalidOperationException("Atendimento exige URL HTTPS e caminho absoluto do token de ServiceAccount.");

    var baseAddress = new UriBuilder(uri) { Path = uri.AbsolutePath.TrimEnd('/') + "/" }.Uri;
    builder.Services.AddHttpClient("Attendance", http =>
    {
        http.BaseAddress = baseAddress;
        http.Timeout = TimeSpan.FromSeconds(2);
    })
        .ConfigurePrimaryHttpMessageHandler(() => InternalServiceTransport.Create(configuration, useProxy: true, useCookies: true))
        .AddTypedClient<IAttendance>((http, _) => new AttendanceHttpClient(http, attendanceTokenFile));
}

builder.Services.AddPublicOpenApi();

var app = builder.Build();
app.UseMiddleware<OrderProblemMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health/startup", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).DisableHttpMetrics();
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).DisableHttpMetrics();
app.Run();

public partial class Program { }
