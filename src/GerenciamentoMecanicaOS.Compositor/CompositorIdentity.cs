using GerenciamentoMecanica.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace GerenciamentoMecanicaOS.Compositor;

internal static class CompositorIdentity
{
    public const string MechanicPolicy = "Mechanic";

    internal static bool IsConfigured(IConfiguration configuration) =>
        !string.IsNullOrWhiteSpace(configuration["Jwt:Issuer"]) &&
        !string.IsNullOrWhiteSpace(configuration["Jwt:Audience"]) &&
        configuration["Jwt:Key"] is { Length: >= 32 };

    public static void AddCompositorIdentity(this IServiceCollection services, IConfiguration configuration)
    {
        var issuer = configuration["Jwt:Issuer"];
        var audience = configuration["Jwt:Audience"];
        var key = configuration["Jwt:Key"];
        var ready = IsConfigured(configuration);

        services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
        {
            if (ready)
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
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key!)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.Zero
                };
            }
            else
            {
                options.Events = new JwtBearerEvents
                {
                    OnMessageReceived = context =>
                    {
                        context.NoResult();
                        return Task.CompletedTask;
                    },
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                            title: "Identidade do usuário indisponível.").ExecuteAsync(context.HttpContext);
                    }
                };
            }
        });

        services.AddAuthorizationBuilder().AddPolicy(MechanicPolicy,
            policy => policy.RequireAuthenticatedUser().RequireRole("Mechanic"));
    }
}
