using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using System.Text;

var builder = WebApplication.CreateBuilder(args);
var configuration = builder.Configuration;
var connection = configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
var issuer = configuration["Jwt:Issuer"] ?? throw new InvalidOperationException("JWT issuer not configured.");
var audience = configuration["Jwt:Audience"] ?? throw new InvalidOperationException("JWT audience not configured.");
var key = configuration["Jwt:Key"];
if (key is null || key.Length < 32)
    throw new InvalidOperationException("JWT signing key must contain at least 32 characters.");

builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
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
builder.Services.AddAuthorization();
builder.Services.AddControllers();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(connection));
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<IOrderStore, PostgreSqlOrderStore>();
builder.Services.AddScoped<OrdersService>();
builder.Services.AddSingleton<UnavailableOrderDependencies>();
builder.Services.AddSingleton<IAttendance>(services => services.GetRequiredService<UnavailableOrderDependencies>());
builder.Services.AddSingleton<IReservations>(services => services.GetRequiredService<UnavailableOrderDependencies>());

var app = builder.Build();
app.UseMiddleware<OrderProblemMiddleware>();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health/live");
app.Run();

public partial class Program { }
