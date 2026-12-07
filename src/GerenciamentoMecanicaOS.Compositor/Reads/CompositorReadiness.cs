using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal sealed class CompositorReadiness(IServiceProvider services, IConfiguration configuration) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        if (!CompositorIdentity.IsConfigured(configuration))
            return HealthCheckResult.Unhealthy("User identity is unavailable.");

        try
        {
            if (await services.GetRequiredService<IOrderReader>().IsReadyAsync(cancellationToken))
                return HealthCheckResult.Healthy();
        }
        catch (Exception error) when (error is HttpRequestException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy("The orders API is unavailable.");
        }

        return HealthCheckResult.Unhealthy("The orders API is unavailable.");
    }
}
