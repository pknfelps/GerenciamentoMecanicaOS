using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaOS.Infrastructure.Observability;
using Dapper;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using Npgsql;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Infrastructure;

public sealed partial class PostgreSqlOrderStore(NpgsqlDataSource dataSource, TimeProvider timeProvider,
    ILogger<PostgreSqlOrderStore>? logger = null, OrderBusinessTelemetry? telemetry = null) : IOrderStore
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
        var transition = await SaveTransitionAsync(connection, transaction, order, null, null, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        await ObserveCommittedAsync(connection, transition);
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
        }, cancellationToken, messageId);

    private async Task<T> MutateCoreAsync<T>(Guid orderId, Func<WorkOrder, NpgsqlConnection, NpgsqlTransaction, Task<T>> mutation,
        CancellationToken cancellationToken, Guid? receivedMessageId = null)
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
        var operationId = order.State.LockOperationId ?? state.LockOperationId;
        CommittedOrderTransition? transition = null;
        if (order.Transition is not null)
            transition = await SaveTransitionAsync(connection, transaction, order, operationId, receivedMessageId, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        await ObserveCommittedAsync(connection, transition);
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

    private async Task<CommittedOrderTransition> SaveTransitionAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, WorkOrder order,
        Guid? operationId, Guid? receivedMessageId, CancellationToken cancellationToken)
    {
        var transition = order.Transition ?? throw new InvalidOperationException("Transição ausente.");
        var orderId = order.State.Id;
        var message = order.Message;
        var messageId = message is null ? receivedMessageId : Guid.NewGuid();
        var transitionId = Guid.NewGuid();
        var stamp = await connection.QuerySingleAsync<TransitionStamp>(new CommandDefinition("""
            INSERT INTO order_status_history(id, order_id, sequence, previous_status, new_status, occurred_at, reason, charge_id,
                quote_version, operation_id, message_id)
            SELECT @Id, @OrderId, COALESCE(MAX(sequence), 0) + 1, @PreviousStatus, @NewStatus,
                GREATEST(@OccurredAt, MAX(occurred_at)), @Reason, @ChargeId, @QuoteVersion, @OperationId, @MessageId
            FROM order_status_history WHERE order_id = @OrderId
            RETURNING sequence AS "Sequence", occurred_at AS "OccurredAt"
            """, new
        {
            Id = transitionId,
            OrderId = orderId,
            PreviousStatus = transition.PreviousStatus?.ToString(),
            NewStatus = transition.NewStatus.ToString(),
            OccurredAt = timeProvider.GetUtcNow().UtcDateTime,
            transition.Reason,
            transition.ChargeId,
            QuoteVersion = QuoteVersion(order),
            OperationId = operationId,
            MessageId = messageId
        }, transaction, cancellationToken: cancellationToken));

        var at = stamp.OccurredAt;
        var committed = new CommittedOrderTransition(transitionId, orderId, stamp.Sequence, transition, at,
            QuoteVersion(order), operationId, messageId);

        // The intent contains owner IDs, never a replicated customer contact or financial projection.
        await connection.ExecuteAsync(new CommandDefinition("""
            INSERT INTO order_outbox(message_id, order_id, message_type, created_at, trace_parent, payload)
            VALUES (@MessageId, @OrderId, 'SendEmail', @CreatedAt, @TraceParent, CAST(@Payload AS jsonb))
            """, new
        {
            MessageId = Guid.NewGuid(), OrderId = orderId, CreatedAt = at, TraceParent = OutboxTelemetry.Capture(),
            Payload = JsonSerializer.Serialize(new
            {
                customer_id = order.State.CustomerId, status = transition.NewStatus.ToString(),
                transition_id = transitionId, quote_version = QuoteVersion(order)
            }, JsonOptions)
        }, transaction, cancellationToken: cancellationToken));

        if (message is null)
            return committed;

        var fields = new Dictionary<string, object>
        {
            ["message_id"] = messageId!.Value, ["message_type"] = message.MessageType, ["schema_version"] = 1,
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
            INSERT INTO order_outbox(message_id, order_id, message_type, created_at, trace_parent, payload)
            VALUES (@MessageId, @OrderId, @MessageType, @CreatedAt, @TraceParent, CAST(@Payload AS jsonb))
            """, new
        {
            MessageId = messageId, OrderId = orderId, message.MessageType, CreatedAt = at, TraceParent = OutboxTelemetry.Capture(),
            Payload = JsonSerializer.Serialize(fields, JsonOptions)
        }, transaction, cancellationToken: cancellationToken));
        return committed;
    }

    private async Task ObserveCommittedAsync(NpgsqlConnection connection, CommittedOrderTransition? transition)
    {
        if (transition is null) return;
        // Never turn a confirmed business change into a retry because observation failed.
        try
        {
            using var activity = OrderBusinessTelemetry.StartTransition(transition);
            logger?.LogInformation(new EventId(2050, "OrderTransitionCommitted"),
                "Transição {transition_id} confirmada na OS {order_id}, sequência {sequence}, de {previous_status} para {new_status}, motivo {reason}, etapa {stage}, resultado {outcome}, em {occurred_at}, versão {quote_version}, operação {operation_id}, mensagem {message_id}, cobrança {charge_id}.",
                transition.Id, transition.OrderId, transition.Sequence, transition.Change.PreviousStatus?.ToString(),
                transition.Change.NewStatus.ToString(), transition.Change.Reason, OrderBusinessTelemetry.Stage(transition.Change.NewStatus),
                OrderBusinessTelemetry.Outcome(transition.Change.Reason), transition.OccurredAt, transition.QuoteVersion,
                transition.OperationId, transition.MessageId, transition.Change.ChargeId);
        if (transition.Change.Reason is "BudgetRejected" or "ReservationCompensated")
            OperationSignals.Record("order.transition", transition.Change.Reason == "BudgetRejected" ? "business_rejected" : "compensated",
                orderId: transition.OrderId, messageId: transition.MessageId, operationId: transition.OperationId,
                quoteVersion: transition.QuoteVersion, chargeId: transition.Change.ChargeId, logger: logger);
            telemetry?.RecordCommitted(transition);
            if (telemetry?.NeedsDuration(transition) != true) return;

            // Independent of a request token canceled after commit; a one-second query budget, no replay.
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            var history = (await connection.QueryAsync<OrderMetricHistory>(new CommandDefinition("""
                SELECT sequence AS "Sequence", new_status AS "Status", occurred_at AS "OccurredAt", reason AS "Reason"
                FROM order_status_history WHERE order_id = @OrderId AND sequence IN (1, @PreviousSequence, @Sequence)
                ORDER BY sequence
                """, new { transition.OrderId, PreviousSequence = transition.Sequence - 1, transition.Sequence },
                commandTimeout: 1, cancellationToken: timeout.Token))).AsList();
            telemetry.RecordDurations(transition, history);
        }
        catch
        {
            try
            {
                telemetry?.RecordFailure();
                logger?.LogWarning(new EventId(2051, "OrderObservationFailed"),
                    "Falha técnica na observação da transição {transition_id} já confirmada na OS {order_id}.", transition.Id, transition.OrderId);
            }
            catch { /* A failing observer must not change the committed operation's result. */ }
        }
    }

    private sealed record TransitionStamp(int Sequence, DateTime OccurredAt);

    private static int? QuoteVersion(WorkOrder order) => order.State.QuoteVersion > 0 ? order.State.QuoteVersion : null;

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
