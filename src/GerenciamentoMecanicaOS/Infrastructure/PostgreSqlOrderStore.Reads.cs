using Dapper;
using GerenciamentoMecanicaOS.Contracts;
using GerenciamentoMecanicaOS.Domain;
using System.Data;

namespace GerenciamentoMecanicaOS.Infrastructure;

public sealed partial class PostgreSqlOrderStore
{
    private const string TimelineFields = """
        t.opened_at AS "CreatedAt", t.repair_completed_at AS "RepairCompletedAt",
        TRUNC(EXTRACT(EPOCH FROM t.duration))::bigint AS "DurationSeconds"
        """;

    private const string SummaryColumns = """
        SELECT o.id AS "OrderId", o.vehicle_id AS "VehicleId", o.status,
        """ + " " + TimelineFields;

    private const string OperationalFilter = "o.status NOT IN ('Finished', 'Delivered')";
    private const string VehicleFilter = "o.vehicle_id = @VehicleId";
    private const string OperationalSort = """
        CASE o.status
            WHEN 'InExecution' THEN 0
            WHEN 'WaitingForExecution' THEN 1
            WHEN 'WaitingForApproval' THEN 2
            WHEN 'InDiagnosis' THEN 3
            WHEN 'Received' THEN 4
            ELSE 5
        END,
        t.opened_at ASC, o.id ASC
        """;

    public async Task<OrderDetailsResponse?> FindDetailsAsync(Guid id, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT o.id AS "OrderId", o.customer_id AS "CustomerId", o.vehicle_id AS "VehicleId", o.status,
                {TimelineFields}, o.approved_quote_version AS "ApprovedQuoteVersion"
            FROM orders o LEFT JOIN order_timeline t ON t.order_id = o.id
            WHERE o.id = @Id;
            {ServicesSql};
            {MaterialsSql};
            """;

        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var rows = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, new { Id = id }, transaction, cancellationToken: cancellationToken));
        var order = await rows.ReadSingleOrDefaultAsync<DetailsRow>();
        var services = (await rows.ReadAsync<OrderItem>()).Select(item => new ServiceQuantity(item.Id, item.Quantity)).ToArray();
        var materials = (await rows.ReadAsync<OrderItem>()).Select(item => new MaterialQuantity(item.Id, item.Quantity)).ToArray();
        await transaction.CommitAsync(cancellationToken);
        return order is null ? null : new(order.OrderId, order.CustomerId, order.VehicleId, order.Status,
            RequireCreationDate(order.CreatedAt), order.RepairCompletedAt, order.DurationSeconds, order.ApprovedQuoteVersion,
            services, materials);
    }

    public async Task<OrderOwnershipResponse?> FindOwnershipAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<OrderOwnershipResponse>(new CommandDefinition("""
            SELECT id AS "OrderId", customer_id AS "CustomerId" FROM orders WHERE id = @Id
            """, new { Id = id }, cancellationToken: cancellationToken));
    }

    public async Task<OrderPaymentStateResponse?> FindPaymentStateAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<OrderPaymentStateResponse>(new CommandDefinition("""
            SELECT id AS "OrderId", status, approved_quote_version AS "ApprovedQuoteVersion" FROM orders WHERE id = @Id
            """, new { Id = id }, cancellationToken: cancellationToken));
    }

    public Task<OrderSummaryPage> ListOperationalAsync(int page, int pageSize, CancellationToken cancellationToken) =>
        ReadPageAsync(OperationalFilter, OperationalSort, null, page, pageSize, cancellationToken);

    public Task<OrderSummaryPage> ListByVehicleAsync(Guid vehicleId, int page, int pageSize, CancellationToken cancellationToken) =>
        ReadPageAsync(VehicleFilter, "t.opened_at DESC, o.id ASC", vehicleId, page, pageSize, cancellationToken);

    private async Task<OrderSummaryPage> ReadPageAsync(string filter, string sort, Guid? vehicleId,
        int page, int pageSize, CancellationToken cancellationToken)
    {
        var sql = $"""
            SELECT COUNT(*) FROM orders o WHERE {filter};
            {SummaryColumns}
            FROM orders o LEFT JOIN order_timeline t ON t.order_id = o.id
            WHERE {filter}
            ORDER BY {sort}
            LIMIT @PageSize OFFSET @Offset;
            """;
        var parameters = new { VehicleId = vehicleId, PageSize = pageSize, Offset = (page - 1L) * pageSize };
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await using var rows = await connection.QueryMultipleAsync(new CommandDefinition(
            sql, parameters, transaction, cancellationToken: cancellationToken));
        var total = await rows.ReadSingleAsync<long>();
        var items = (await rows.ReadAsync<SummaryRow>())
            .Select(row => new OrderSummaryResponse(row.OrderId, row.VehicleId, row.Status, RequireCreationDate(row.CreatedAt),
                row.RepairCompletedAt, row.DurationSeconds)).ToArray();
        await transaction.CommitAsync(cancellationToken);
        return new(items, page, pageSize, total);
    }

    private static DateTime RequireCreationDate(DateTime? createdAt) =>
        createdAt ?? throw new OrderFailure(OrderFailureKind.Unavailable, "A data de abertura da OS está indisponível.");

    private sealed record DetailsRow(Guid OrderId, Guid CustomerId, Guid VehicleId, string Status, DateTime? CreatedAt,
        DateTime? RepairCompletedAt, long? DurationSeconds, int? ApprovedQuoteVersion);

    private sealed record SummaryRow(Guid OrderId, Guid VehicleId, string Status, DateTime? CreatedAt,
        DateTime? RepairCompletedAt, long? DurationSeconds);
}
