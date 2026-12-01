using Dapper;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using Npgsql;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Infrastructure;

public sealed partial class PostgreSqlOrderStore(NpgsqlDataSource dataSource, TimeProvider timeProvider) : IOrderStore
{
    private const string StateSql = """
        SELECT id, customer_id AS "CustomerId", vehicle_id AS "VehicleId", status,
            reservation_confirmed AS "ReservationConfirmed", quote_version AS "QuoteVersion",
            lock_operation_id AS "LockOperationId", approved_quote_version AS "ApprovedQuoteVersion"
        FROM orders WHERE id = @Id
        """;
    private const string ServicesSql = "SELECT service_id AS id, quantity FROM order_services WHERE order_id = @Id ORDER BY service_id";
    private const string MaterialsSql = "SELECT material_id AS id, quantity FROM order_materials WHERE order_id = @Id ORDER BY material_id";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task CreateAsync(WorkOrder order, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var state = order.State;
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO orders(id, customer_id, vehicle_id, status, reservation_confirmed, quote_version)
            VALUES (@Id, @CustomerId, @VehicleId, @Status, @ReservationConfirmed, @QuoteVersion)
            """, Values(state), transaction, cancellationToken: cancellationToken));
        await SaveServicesAsync(connection, transaction, state.Id, order.Services, cancellationToken);
        await SaveMaterialsAsync(connection, transaction, state.Id, order.Materials, cancellationToken);
        await SaveTransitionAsync(connection, transaction, order, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<OrderState?> FindAsync(Guid orderId, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await connection.QuerySingleOrDefaultAsync<OrderRow>(new CommandDefinition(StateSql, new { Id = orderId },
            cancellationToken: cancellationToken));
        return row?.ToState();
    }

    public Task<T> MutateAsync<T>(Guid orderId, Func<WorkOrder, T> mutation, CancellationToken cancellationToken) =>
        MutateCoreAsync(orderId, (order, _, _) => Task.FromResult(mutation(order)), cancellationToken);

    public Task<SignalResult> ConsumeAsync(Guid orderId, Guid messageId, OrderSignal signal, CancellationToken cancellationToken) =>
        MutateCoreAsync(orderId, async (order, connection, transaction) =>
        {
            var args = new { MessageId = messageId, OrderId = orderId, ReceivedAt = timeProvider.GetUtcNow().UtcDateTime };
            if (await connection.ExecuteScalarAsync<bool>(new CommandDefinition(
                "SELECT EXISTS (SELECT 1 FROM order_processed_messages WHERE message_id = @MessageId)",
                args, transaction, cancellationToken: cancellationToken)))
                return SignalResult.Obsolete;

            var result = order.ApplySignal(signal);
            if (result != SignalResult.AwaitingPrerequisite)
                await connection.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO order_processed_messages (message_id, order_id, processed_at)
                    VALUES (@MessageId, @OrderId, @ReceivedAt)
                    """, args, transaction, cancellationToken: cancellationToken));
            return result;
        }, cancellationToken);

    private async Task<T> MutateCoreAsync<T>(Guid orderId, Func<WorkOrder, NpgsqlConnection, NpgsqlTransaction, Task<T>> mutation,
        CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var args = new { Id = orderId };
        var row = await connection.QuerySingleOrDefaultAsync<OrderRow>(new CommandDefinition(
            StateSql + " FOR UPDATE", args, transaction, cancellationToken: cancellationToken));
        if (row is null)
            throw new OrderFailure(OrderFailureKind.NotFound, "Ordem não encontrada");

        var state = row.ToState();
        var services = (await connection.QueryAsync<OrderItem>(new CommandDefinition(ServicesSql, args, transaction,
            cancellationToken: cancellationToken))).AsList();
        var materials = (await connection.QueryAsync<OrderItem>(new CommandDefinition(MaterialsSql, args, transaction,
            cancellationToken: cancellationToken))).AsList();
        var payload = await connection.QuerySingleOrDefaultAsync<string>(new CommandDefinition(
            "SELECT payload::text FROM order_reservation_operations WHERE order_id = @Id", args, transaction,
            cancellationToken: cancellationToken));
        var pending = payload is null ? null : JsonSerializer.Deserialize<PendingReservation>(payload, JsonOptions)
            ?? throw new InvalidOperationException("Operação de reserva inválida no banco.");

        var order = new WorkOrder(state, services, materials, pending);
        var result = await mutation(order, connection, transaction);

        if (order.State != state)
            await connection.ExecuteAsync(new CommandDefinition("""
                UPDATE orders SET status = @Status, reservation_confirmed = @ReservationConfirmed,
                    quote_version = @QuoteVersion, lock_operation_id = @LockOperationId, approved_quote_version = @ApprovedQuoteVersion
                WHERE id = @Id
                """, Values(order.State), transaction, cancellationToken: cancellationToken));
        if (!ReferenceEquals(order.Services, services))
            await SaveServicesAsync(connection, transaction, orderId, order.Services, cancellationToken);
        if (!ReferenceEquals(order.Materials, materials))
            await SaveMaterialsAsync(connection, transaction, orderId, order.Materials, cancellationToken);
        if (order.Pending != pending)
            await SavePendingAsync(connection, transaction, orderId, order.Pending, cancellationToken);
        if (order.Transition is not null)
            await SaveTransitionAsync(connection, transaction, order, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return result;
    }

    private static async Task SaveServicesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orderId,
        IReadOnlyList<OrderItem> items, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM order_services WHERE order_id = @OrderId",
            new { OrderId = orderId }, transaction, cancellationToken: cancellationToken));
        if (items.Count != 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO order_services(order_id, service_id, quantity) VALUES (@OrderId, @Id, @Quantity)
                """, items.Select(item => new { OrderId = orderId, item.Id, item.Quantity }), transaction,
                cancellationToken: cancellationToken));
    }

    private static async Task SaveMaterialsAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid orderId,
        IReadOnlyList<OrderItem> items, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition("DELETE FROM order_materials WHERE order_id = @OrderId",
            new { OrderId = orderId }, transaction, cancellationToken: cancellationToken));
        if (items.Count != 0)
            await connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO order_materials(order_id, material_id, quantity) VALUES (@OrderId, @Id, @Quantity)
                """, items.Select(item => new { OrderId = orderId, item.Id, item.Quantity }), transaction,
                cancellationToken: cancellationToken));
    }

    private static Task SavePendingAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, Guid id,
        PendingReservation? pending, CancellationToken cancellationToken) =>
        pending is null
            ? connection.ExecuteAsync(new CommandDefinition("DELETE FROM order_reservation_operations WHERE order_id = @Id",
                new { Id = id }, transaction, cancellationToken: cancellationToken))
            : connection.ExecuteAsync(new CommandDefinition("""
                INSERT INTO order_reservation_operations(order_id, payload) VALUES (@Id, CAST(@Payload AS jsonb))
                ON CONFLICT(order_id) DO UPDATE SET payload = EXCLUDED.payload
                """, new { Id = id, Payload = JsonSerializer.Serialize(pending, JsonOptions) }, transaction,
                cancellationToken: cancellationToken));

    private async Task SaveTransitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WorkOrder order,
        CancellationToken cancellationToken)
    {
        var transition = order.Transition ?? throw new InvalidOperationException("Transição ausente.");
        var orderId = order.State.Id;
        var at = await connection.QuerySingleAsync<DateTime>(new CommandDefinition("""
            INSERT INTO order_status_history(id, order_id, sequence, previous_status, new_status, occurred_at, reason, charge_id)
            SELECT @Id, @OrderId, COALESCE(MAX(sequence), 0) + 1, @PreviousStatus, @NewStatus,
                GREATEST(@OccurredAt, MAX(occurred_at)), @Reason, @ChargeId
            FROM order_status_history WHERE order_id = @OrderId
            RETURNING occurred_at
            """, new
        {
            Id = Guid.NewGuid(),
            OrderId = orderId,
            PreviousStatus = transition.PreviousStatus?.ToString(),
            NewStatus = transition.NewStatus.ToString(),
            OccurredAt = timeProvider.GetUtcNow().UtcDateTime,
            transition.Reason,
            transition.ChargeId
        }, transaction, cancellationToken: cancellationToken));

        if (order.Message is not { } message)
            return;

        var messageId = Guid.NewGuid();
        var fields = new Dictionary<string, object>
        {
            ["message_id"] = messageId, ["message_type"] = message.MessageType, ["schema_version"] = 1,
            ["order_id"] = orderId, ["quote_version"] = message.QuoteVersion
        };
        if (message.MessageType == "GenerateQuote")
            fields["operation_id"] = message.LockOperationId;
        else
        {
            fields["lock_operation_id"] = message.LockOperationId;
            fields["completed_at"] = at;
        }
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO order_outbox(message_id, order_id, message_type, created_at, payload)
            VALUES (@MessageId, @OrderId, @MessageType, @CreatedAt, CAST(@Payload AS jsonb))
            """, new
        {
            MessageId = messageId, OrderId = orderId, message.MessageType, CreatedAt = at,
            Payload = JsonSerializer.Serialize(fields, JsonOptions)
        }, transaction, cancellationToken: cancellationToken));
    }

    private static object Values(OrderState state) => new
    {
        state.Id, state.CustomerId, state.VehicleId, Status = state.Status.ToString(),
        state.ReservationConfirmed, state.QuoteVersion, state.LockOperationId, state.ApprovedQuoteVersion
    };

    private sealed record OrderRow(Guid Id, Guid CustomerId, Guid VehicleId, string Status, bool ReservationConfirmed,
        int QuoteVersion, Guid? LockOperationId, int? ApprovedQuoteVersion)
    {
        public OrderState ToState() =>
            new(Id, CustomerId, VehicleId, Enum.Parse<OrderStatus>(Status), ReservationConfirmed,
                QuoteVersion, LockOperationId, ApprovedQuoteVersion);
    }
}
