using Microsoft.Extensions.Diagnostics.HealthChecks;
using Npgsql;

namespace GerenciamentoMecanicaOS.Infrastructure;

internal sealed class OrderDatabaseHealthCheck(NpgsqlDataSource dataSource) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken)
    {
        await using var command = dataSource.CreateCommand("""
            SELECT 1 FROM public.orders, public.order_outbox, public.order_processed_messages LIMIT 0
            """);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return HealthCheckResult.Healthy();
    }
}
