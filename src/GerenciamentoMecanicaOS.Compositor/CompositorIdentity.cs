using GerenciamentoMecanica.Authentication;

namespace GerenciamentoMecanicaOS.Compositor;

internal static class CompositorIdentity
{
    public const string MechanicPolicy = "Mechanic";

    public static void AddCompositorIdentity(this IServiceCollection services)
    {
        services.AddGatewayUserIdentity();
        services.AddAuthorizationBuilder().AddPolicy(MechanicPolicy,
            policy => policy.AddAuthenticationSchemes(GatewayUserIdentity.SchemeName)
                .RequireAuthenticatedUser().RequireRole("Mechanic"));
    }
}
